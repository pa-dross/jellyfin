using System;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Api.Models.LibraryDtos;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Api.Controllers;

public partial class LibraryController
{
    private const string MediaAddStatusCreated = "Created";
    private const string MediaAddStatusExists = "Exists";
    private const string MediaAddStatusReplaced = "Replaced";
    private const string MediaAddStatusInvalid = "Invalid";
    private const string MediaAddStatusNotFound = "NotFound";
    private const string MediaAddStatusNoParent = "NoParent";
    private const string MediaAddStatusIgnored = "Ignored";
    private const string MediaAddStatusConflict = "Conflict";
    private const string MediaAddStatusError = "Error";

    private MediaAddPathResultDto AddMediaPath(string path, bool refreshExisting, bool refreshNewItems)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return CreateResult(path, MediaAddStatusInvalid, "Path must not be empty.");
        }

        string normalizedPath;
        try
        {
            normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return CreateResult(path, MediaAddStatusInvalid, ex.Message);
        }

        bool isDirectory;
        try
        {
            isDirectory = _fileSystem.DirectoryExists(normalizedPath);
            if (!isDirectory && !_fileSystem.FileExists(normalizedPath))
            {
                return CreateResult(path, MediaAddStatusNotFound, "Path does not exist on the Jellyfin server.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error checking added media path {Path}", normalizedPath);
            return CreateResult(path, MediaAddStatusError, ex.Message);
        }

        try
        {
            return AddExistingMediaPath(path, normalizedPath, isDirectory, refreshExisting, refreshNewItems);
        }
        catch (Exception ex)
        {
            // Lookups can fail (eg. db or network mount errors), never fail the request
            _logger.LogError(ex, "Error adding media path {Path}", normalizedPath);
            return CreateResult(path, MediaAddStatusError, ex.Message);
        }
    }

    private MediaAddPathResultDto AddExistingMediaPath(
        string path,
        string normalizedPath,
        bool isDirectory,
        bool refreshExisting,
        bool refreshNewItems)
    {
        var existing = _libraryManager.FindByPath(normalizedPath, null);
        if (existing is not null)
        {
            return OnExistingItem(path, existing, existing.GetParent() as Folder, normalizedPath, refreshExisting);
        }

        var addTarget = GetAddTarget(normalizedPath, isDirectory);
        if (addTarget is null)
        {
            return CreateResult(path, MediaAddStatusNoParent, "No existing Jellyfin folder parent was found for this path.");
        }

        var (parent, childPath) = addTarget.Value;
        var alreadyCreated = _libraryManager.FindByPath(childPath, null);
        if (alreadyCreated is not null)
        {
            return OnExistingItem(path, alreadyCreated, parent, childPath, refreshExisting);
        }

        var directoryService = new DirectoryService(_fileSystem);
        BaseItem? resolvedItem;
        try
        {
            resolvedItem = _libraryManager.ResolvePath(
                _fileSystem.GetFileSystemInfo(childPath),
                parent,
                directoryService,
                _libraryManager.GetContentType(parent));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error resolving added media path {Path}", childPath);
            return CreateResult(path, MediaAddStatusError, ex.Message, parent, childPath);
        }

        // Nothing recognized (eg. stale rclone dir cache or no media yet)
        if (resolvedItem is null)
        {
            return CreateResult(path, MediaAddStatusIgnored, "Path could not be resolved to a Jellyfin item.", parent, childPath);
        }

        // Resolved item already known (eg. movie folder resolved to its known file)
        var known = _libraryManager.GetItemById(resolvedItem.Id)
            ?? (string.IsNullOrEmpty(resolvedItem.Path) ? null : _libraryManager.FindByPath(resolvedItem.Path, null));
        if (known is not null)
        {
            return OnExistingItem(path, known, parent, childPath, refreshExisting);
        }

        // Folder already holds known items (eg. file replaced by an upgrade), don't create a duplicate
        BaseItem? staleItem = null;
        if (isDirectory || !string.Equals(childPath, normalizedPath, StringComparison.Ordinal))
        {
            var conflict = GetKnownChildUnder(parent, childPath);
            if (conflict is not null)
            {
                // Known media still present, or replacement not allowed
                if (!refreshExisting || KnownFileExists(conflict.Path))
                {
                    return CreateResult(path, MediaAddStatusConflict, "Path already contains a library item, a parent refresh is required.", parent, childPath, conflict);
                }

                // Renamed replacement (eg. quality upgrade), old file is gone
                staleItem = conflict;
            }
        }

        resolvedItem.SetParent(parent);
        try
        {
            _libraryManager.CreateItems([resolvedItem], parent, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Can race with a scheduled scan on the path key
            _logger.LogError(ex, "Error saving added media path {Path}", childPath);
            return CreateResult(path, MediaAddStatusError, ex.Message, parent, childPath);
        }

        if (staleItem is not null)
        {
            _logger.LogInformation("Media path {Path} replaces {StalePath}", resolvedItem.Path, staleItem.Path);

            // Same removal as the scheduled scan, db only
            try
            {
                staleItem.SetParent(null);
                _libraryManager.DeleteItem(staleItem, new DeleteOptions { DeleteFileLocation = false }, parent, false);
            }
            catch (Exception ex)
            {
                // New item exists, a later scan will clean up
                _logger.LogError(ex, "Error removing replaced media item {Path}", staleItem.Path);
            }
        }

        // After the delete so the first refresh reattaches detached user data
        if (refreshNewItems)
        {
            QueueRefresh(resolvedItem);
        }

        return CreateResult(path, staleItem is null ? MediaAddStatusCreated : MediaAddStatusReplaced, null, parent, childPath, resolvedItem);
    }

    private bool KnownFileExists(string path)
    {
        try
        {
            return _fileSystem.FileExists(path);
        }
        catch (Exception ex)
        {
            // Assume present, never replace blindly
            _logger.LogWarning(ex, "Error checking known media file {Path}", path);
            return true;
        }
    }

    private MediaAddPathResultDto OnExistingItem(string path, BaseItem item, Folder? parent, string resolvedPath, bool refreshExisting)
    {
        if (refreshExisting)
        {
            QueueRefresh(item);
        }

        return CreateResult(path, MediaAddStatusExists, null, parent, resolvedPath, item);
    }

    private (Folder Parent, string ChildPath)? GetAddTarget(string path, bool isDirectory)
    {
        var childPath = isDirectory
            ? Path.TrimEndingDirectorySeparator(path)
            : path;

        while (!string.IsNullOrEmpty(childPath))
        {
            var parentPath = Path.GetDirectoryName(childPath);
            if (string.IsNullOrEmpty(parentPath))
            {
                return null;
            }

            if (_libraryManager.FindByPath(parentPath, true) is Folder parent)
            {
                return (parent, childPath);
            }

            childPath = Path.TrimEndingDirectorySeparator(parentPath);
        }

        return null;
    }

    private BaseItem? GetKnownChildUnder(Folder parent, string childPath)
    {
        // Db lookup, the replaced file may already be gone from disk
        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            ParentId = parent.Id,
            DtoOptions = new DtoOptions(false)
            {
                EnableImages = false
            }
        }).FirstOrDefault(i => !string.IsNullOrEmpty(i.Path)
            && (_fileSystem.AreEqual(i.Path, childPath) || _fileSystem.ContainsSubPath(childPath, i.Path)));
    }

    private void QueueRefresh(BaseItem item)
    {
        var refreshOptions = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            IsAutomated = true
        };

        _providerManager.QueueRefresh(item.Id, refreshOptions, RefreshPriority.High);
    }

    private static MediaAddPathResultDto CreateResult(
        string requestedPath,
        string status,
        string? error,
        Folder? parent = null,
        string? resolvedPath = null,
        BaseItem? item = null)
        => new()
        {
            Path = requestedPath,
            ItemPath = item?.Path,
            ResolvedPath = resolvedPath,
            ParentPath = parent?.Path,
            ItemId = item?.Id,
            ParentId = parent?.Id,
            ItemName = item?.Name,
            ItemType = item?.GetType().Name,
            Status = status,
            Error = error
        };
}
