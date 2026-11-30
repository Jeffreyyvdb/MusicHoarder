# Build stage
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Copy project files first so NuGet restore is cached independently of source changes
COPY MusicHoarder.Api/MusicHoarder.Api.csproj MusicHoarder.Api/
COPY MusicHoarder.ServiceDefaults/MusicHoarder.ServiceDefaults.csproj MusicHoarder.ServiceDefaults/

# Restore and publish for linux-x64 only, as the SDK container target does for the released image
# (and as the x86_64 deno download below already assumes). Without a runtime id the publish output
# carries every platform's native libraries: 486 MB of `runtimes/`, 320 MB of it for Windows, in
# the one layer that every source change replaces.
RUN dotnet restore MusicHoarder.Api/MusicHoarder.Api.csproj -r linux-x64

# Copy source and publish
COPY MusicHoarder.Api/ MusicHoarder.Api/
COPY MusicHoarder.ServiceDefaults/ MusicHoarder.ServiceDefaults/

RUN dotnet publish MusicHoarder.Api/MusicHoarder.Api.csproj \
    -c Release \
    -r linux-x64 \
    --self-contained false \
    -o /app/publish \
    --no-restore

# yt-dlp is fetched in a stage of its own so that the runtime stage can take it with a plain
# `COPY --link`: that layer does not depend on the ones under it, and a deno bump leaves it alone.
# (--link is not applied to a copy that also sets a mode, hence the mode is set here.) --checksum
# fails the build on a mismatch, as `sha256sum -c` does for deno.
FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.11.23
ARG YTDLP_SHA256=249ddb058234276bc449b9cd9492aad9f133bda5923c61a9e39983ae114ef17d
ADD --chmod=755 --checksum=sha256:${YTDLP_SHA256} \
    https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/yt-dlp_linux /yt-dlp

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime

# Runtime deps:
#   - libchromaprint-tools → fpcalc for acoustic fingerprinting (AcoustID)
#   - ffmpeg               → audio extraction/remux for the wishlist yt-dlp downloader
#   - yt-dlp (self-contained PyInstaller build) → fetches wishlist tracks from YouTube
#   - deno                 → JS runtime yt-dlp REQUIRES to solve YouTube's player challenge.
#                            Recent yt-dlp deprecated extraction without one ("No supported
#                            JavaScript runtime could be found" → ERROR). yt-dlp auto-detects
#                            deno on PATH, so no --js-runtimes flag is needed. See
#                            https://github.com/yt-dlp/yt-dlp/wiki/EJS
#   - curl / unzip         → container healthcheck + fetching the deno binary
RUN apt-get update && apt-get install -y --no-install-recommends \
    libchromaprint-tools \
    ffmpeg \
    curl \
    unzip \
    && rm -rf /var/lib/apt/lists/*

# Pinned tool versions. The checksums are the ones each project publishes for the asset
# (yt-dlp: SHA2-256SUMS, deno: <asset>.sha256sum); the build fails if a download differs.
# .github/workflows/tool-pins.yml opens a PR when a newer release is out. Keep these four ARG
# lines identical in Dockerfile and Dockerfile.api-base.
#
# The deno pair sits below the apt layer on purpose, and the yt-dlp pair in its own stage: a RUN
# is rebuilt when any ARG declared above it changes, used or not, so pins at the top of this stage
# would make every bump reinstall ffmpeg. Here a deno bump rebuilds the deno layer and a yt-dlp
# bump the yt-dlp layer, and nothing else.
ARG DENO_VERSION=v2.9.8
ARG DENO_SHA256=e890975bc2549807bbcc0b584ffafda72cc7c93349dd99c80483dd784f6c4609
RUN curl -fsSL "https://github.com/denoland/deno/releases/download/${DENO_VERSION}/deno-x86_64-unknown-linux-gnu.zip" -o /tmp/deno.zip \
    && echo "${DENO_SHA256}  /tmp/deno.zip" | sha256sum -c - \
    && unzip -o /tmp/deno.zip -d /usr/local/bin \
    && chmod a+rx /usr/local/bin/deno \
    && rm -f /tmp/deno.zip

COPY --link --from=ytdlp /yt-dlp /usr/local/bin/yt-dlp

# Runs the app as PUID/PGID when they are set, else as root. Same script as Dockerfile.api-base.
COPY --chmod=755 docker/api-entrypoint.sh /usr/local/bin/mh-entrypoint

ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080

# Dokploy reads this to gate zero-downtime traffic switching
# (https://docs.dokploy.com/docs/core/applications/zero-downtime).
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS http://localhost:8080/alive || exit 1

# The app goes last: it is the one layer every source change replaces.
WORKDIR /app
COPY --link --from=build /app/publish /app/

ENTRYPOINT ["/usr/local/bin/mh-entrypoint", "dotnet", "MusicHoarder.Api.dll"]
