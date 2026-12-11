# Streaming-FLAC acquisition sidecar for MusicHoarder. Opt-in and off by default — pulled from GHCR
# only when the `spotiflac` Compose profile is active; never part of the published api/frontend images.
FROM python:3.13-slim@sha256:168d3a5d10f2152f8e8d77b6843ac82c22a846cfefeef7afdf9aa630404e82a7

# Runtime dependencies for `mornye` and its extensions:
# - tini: reaps zombie Chromium/Xvfb/Node child processes when running as PID 1
# - procps: process inspection used by headless-browser cleanup helpers
# - ca-certificates: HTTPS to the extension registry and provider backends
# - ffmpeg, flac: DASH/M4A->FLAC remuxing and audio stream validation
# - nodejs: runs the qobuz-web / tidal-web JavaScript extensions
# - xvfb, chromium, fonts-liberation: solves the signed-session verification challenge headlessly
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        tini \
        procps \
        ca-certificates \
        ffmpeg \
        flac \
        nodejs \
        xvfb \
        chromium \
        fonts-liberation \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY app.py .

# The shared staging dir is bind-mounted here at the SAME absolute path the API sees, so the file
# paths returned to MusicHoarder resolve on both sides (see docker-compose in docs/SELF_HOSTING.md).
EXPOSE 8000

HEALTHCHECK --interval=30s --timeout=10s --start-period=45s \
    CMD python -c "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://localhost:8000/live').status==200 else 1)"

ENTRYPOINT ["tini", "--"]
CMD ["uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8000"]
