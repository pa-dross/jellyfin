using System;
using System.Collections.Generic;

namespace Jellyfin.Api.Models.LibraryDtos;

/// <summary>
/// Result of directly adding media paths to the library.
/// </summary>
public class MediaAddResultDto
{
    /// <summary>
    /// Gets or sets the per-path add results.
    /// </summary>
    public IReadOnlyList<MediaAddPathResultDto> Results { get; set; } = Array.Empty<MediaAddPathResultDto>();
}
