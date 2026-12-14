# check=skip=InvalidDefaultArgInFrom
# Jellyfin with jellyfin/jellyfin#15906: only the server is rebuilt from this
# fork; web client, jellyfin-ffmpeg, fonts and drivers come unchanged from the
# official image of the same version.
#
#   docker build -f patched/Dockerfile --build-arg JELLYFIN_VERSION=12.4 -t jellyfin:12.4-patched .

ARG JELLYFIN_VERSION
ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS server

WORKDIR /src
COPY . .
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1

# Same options as jellyfin-packaging/docker/Dockerfile, so the published file
# set overlays the official one exactly. x64 only: the media node is amd64.
RUN dotnet publish Jellyfin.Server --arch x64 --configuration Release \
    --output=/server --self-contained \
    -p:DebugSymbols=false -p:DebugType=none

FROM jellyfin/jellyfin:${JELLYFIN_VERSION}

ARG JELLYFIN_VERSION
# Overwrites the official server; /jellyfin/jellyfin-web is not produced by the
# publish above and stays the one from the base image.
COPY --from=server /server /jellyfin

LABEL org.opencontainers.image.source="https://github.com/pa-dross/jellyfin"
LABEL org.opencontainers.image.version="${JELLYFIN_VERSION}-patched"
LABEL org.opencontainers.image.description="Jellyfin ${JELLYFIN_VERSION} with jellyfin/jellyfin#15906"
