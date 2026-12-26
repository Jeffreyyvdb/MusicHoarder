# syntax=docker/dockerfile:1
# The line above must stay first. `ADD --checksum` below needs Dockerfile 1.6, and Docker 24's
# built-in frontend is 1.5: with the directive BuildKit fetches a current frontend instead.

# Build stage
FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS build
WORKDIR /src

# Copy project files first so NuGet restore is cached independently of source changes
COPY MusicHoarder.Api/MusicHoarder.Api.csproj MusicHoarder.Api/
COPY MusicHoarder.ServiceDefaults/MusicHoarder.ServiceDefaults.csproj MusicHoarder.ServiceDefaults/

# Restore and publish for the image's own architecture only, as the SDK container target does for
# the released image. Without one the publish output carries every platform's native libraries:
# 486 MB of `runtimes/`, 320 MB of it for Windows, in the one layer that every source change
# replaces. (The yt-dlp and deno downloads below are x86_64, so only an amd64 image has working
# tools; on arm64 the API itself still gets the right native libraries.)
ARG TARGETARCH
RUN dotnet restore MusicHoarder.Api/MusicHoarder.Api.csproj -a $TARGETARCH

# Copy source and publish
COPY MusicHoarder.Api/ MusicHoarder.Api/
COPY MusicHoarder.ServiceDefaults/ MusicHoarder.ServiceDefaults/

RUN dotnet publish MusicHoarder.Api/MusicHoarder.Api.csproj \
    -c Release \
    -a $TARGETARCH \
    --self-contained false \
    -p:RunAnalyzers=false \
    -o /app/publish \
    --no-restore

# yt-dlp is fetched in a stage of its own so that the runtime stage can take it with a plain
# `COPY --link`. Under buildx or the containerd image store that layer does not depend on the
# ones under it, so a deno bump leaves it alone. (--link is not applied to a copy that also sets
# a mode, hence the mode is set here.) The classic image store, which the deploy job's
# `docker build` uses, has no independent layers: there a deno bump also replaces the yt-dlp
# layer. --checksum fails the build on a mismatch, as `sha256sum -c` does for deno.
FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256=57fb976d662123be366065e364f0f4a8924007c2988c7b1ca3b309201333cc7a
ADD --chmod=755 --checksum=sha256:${YTDLP_SHA256} \
    https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/yt-dlp_linux /yt-dlp

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:7307feb1b08419ff3d001b9f0280fbc090f5ec31f8de3caddac5b460e9e284a9 AS runtime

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
# would make every bump reinstall ffmpeg. Here neither bump touches the apt layer: a yt-dlp bump
# replaces the yt-dlp layer, and a deno bump the deno layer (and, on the classic image store, the
# yt-dlp layer above it).
ARG DENO_VERSION=v2.9.10
ARG DENO_SHA256=8ce63c0f2940d01c56d01c24669876398f2308ace98791f0648e882e09cb2b63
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
