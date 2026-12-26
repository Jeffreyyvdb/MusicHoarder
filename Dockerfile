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

# yt-dlp has a stage of its own; Dockerfile.api-base says why.
FROM scratch AS ytdlp
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256=57fb976d662123be366065e364f0f4a8924007c2988c7b1ca3b309201333cc7a
ADD --chmod=755 --checksum=sha256:${YTDLP_SHA256} \
    https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/yt-dlp_linux /yt-dlp

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:7307feb1b08419ff3d001b9f0280fbc090f5ec31f8de3caddac5b460e9e284a9 AS runtime

# Runtime deps: Dockerfile.api-base lists what each one is for.
RUN apt-get update && apt-get install -y --no-install-recommends \
    libchromaprint-tools \
    ffmpeg \
    curl \
    unzip \
    && rm -rf /var/lib/apt/lists/*

# Pinned tool versions; Dockerfile.api-base explains the checksums and the stage order. Keep these
# four ARG lines identical in Dockerfile and Dockerfile.api-base.
ARG DENO_VERSION=v2.9.9
ARG DENO_SHA256=96d071a7efe3104f3aab665ea4cfd7be8268a9b0e1ecdb4648b0108da91dd909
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
