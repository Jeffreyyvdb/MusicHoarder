# spotiflac sidecar

A thin FastAPI wrapper around the [`mornye`](https://pypi.org/project/mornye/) pip module (the
active successor to `SpotiFLAC`) that MusicHoarder's `spotiflac` download provider calls to fetch
true-lossless FLAC. MusicHoarder owns all metadata, so this wrapper runs with enrichment, lyrics,
canvas, and artwork **off** and just writes one untagged FLAC.

> **Opt-in and legally grey.** This sidecar is a **separate** container, never baked into the published
> MusicHoarder images, and off unless the operator wires it up (the self-host compose keeps it behind a
> profile; the hosted stack ships it idle until its env is set). It relays through third-party servers to acquire
> lossless audio, which is against those streaming services' terms of service — run it only where
> that's acceptable to you. MusicHoarder talks to it over HTTP as an opaque endpoint; nothing about
> it is compiled into `MusicHoarder.Api`. Off unless you explicitly enable it (see below).

## Credits

Wraps **Mornye** ([mornyeapp/Mornye-Python](https://github.com/mornyeapp/Mornye-Python), formerly
`SpotiFLAC-Module-Version`) and its official extension registry
([mornyeapp/Mornye-Extension](https://github.com/mornyeapp/Mornye-Extension)) — originally derived
from [@afkarxyz/SpotiFLAC](https://github.com/afkarxyz/SpotiFLAC). This wrapper only installs the
published `mornye` PyPI package and syncs extensions from the configured registry; it does not
vendor their source. All acquisition logic lives in that module and its extensions — this folder is
just the HTTP glue.

## HTTP contract (matches `StreamingFlacSidecarClient.cs`)

| Endpoint | Response |
|---|---|
| `GET /health` | `200` `{"status":"ok","providers":["tidal"],"unhealthy_providers":{"qobuz":"HTTP 503"}}` (at least one working lossless provider) · `503` `{"status":"unhealthy","providers":[],"error":"..."}` (zero working providers) |
| `POST /acquire` | `{"status":"ok","file":"<abs path>","provider":"tidal"}` · `{"status":"not_found","error":"no lossless source"}` · `{"status":"unavailable","error":"provider session unavailable"}` · `{"status":"error","error":"..."}` |

`POST /acquire` body: `{spotify_url, quality, services, output_dir, filename_stem, timeout_s, isrc}` (`isrc` optional). The file
is written to `{output_dir}/{filename_stem}.flac` — `output_dir` is the shared staging volume, mounted
into **both** containers at the same absolute path so the returned path resolves on the API side too.

Error classification:
- `not_found` is returned **only** when every attempted provider affirmatively reports that the
  track (or requested lossless tier) is absent from its catalog and no provider suffered an upstream
  outage, auth, session, config, or transport error.
- `unavailable` is returned when any attempted provider failed because the gateway refused or lost the
  signed session (its bot check did not pass, or `mornye` is pausing before the next verification).
  That provider was never asked for the track, so MusicHoarder moves on to the next download provider,
  remembers the fallback, and offers the song to this sidecar again later.
  Once `mornye` reports that pause, the providers behind the gateway are skipped and `/acquire` answers
  `unavailable` at once (custom endpoints are still asked). A background retry of the last skipped song,
  after 5 minutes and then up to 30 minutes apart, turns them back on. `/health` shows
  `session unavailable` for them meanwhile.
- `error` is returned for other upstream failures (e.g. HTTP 429/503, dead relays, missing extensions,
  timeouts) so MusicHoarder stops the chain and retries instead of silently falling through on every
  track.

## Enable it (Compose)

The `spotiflac` service already ships in `docker-compose.yml` **behind a Compose profile**, pulling its
image from GHCR. Turning it on is pure `.env` — no compose editing (so it works even with a read-only
Git-synced compose):

```dotenv
COMPOSE_PROFILES=spotiflac          # starts the sidecar container
SPOTIFLAC_SIDECAR_URL=http://spotiflac:8000
# The default chain already leads with spotiflac (spotiflac -> slskd -> yt-dlp), so DOWNLOAD_PROVIDER_*
# only needs setting to change that order.
# optional: pin the image / use your own backends / override extension registry
# SPOTIFLAC_VERSION=latest
# SPOTIFLAC_TIDAL_CUSTOM_API=...
# SPOTIFLAC_QOBUZ_LOCAL_API_URL=...
# SPOTIFLAC_REGISTRIES=...
```

Then `docker compose up -d`. Leave `COMPOSE_PROFILES` unset and the sidecar never starts.

## Enable it (hosted stack — Dokploy / Docker Stack)

The generated prod compose (`MusicHoarder.AppHost/aspire-output/docker-compose.yaml`) carries the same
service **without** the profile: `docker stack deploy` rejects compose profiles (`Additional property
profiles is not allowed`), and its `replicas` cannot be an env var, so the task always runs. The
*feature* is gated purely by deploy env — with `SPOTIFLAC_SIDECAR_URL` empty the provider reports
"not found" and the container idles. To turn it on, set these in Dokploy and redeploy:

```dotenv
SPOTIFLAC_SIDECAR_URL=http://spotiflac:8000   # the default chain already leads with spotiflac
ENABLE_WISHLIST_DOWNLOADS=true               # only needed if that instance downloads at all
```

The stack deploy runs with `--resolve-image always`, so the mutable `:latest` tag re-pulls on every
deploy. `:latest` follows `main`; each weekly release also tags the sidecar as of that release
(`X.Y.Z`, no `v`), so pin `SPOTIFLAC_VERSION` to one to freeze it instead. Both are built by
`.github/workflows/aspire-deploy.yml`.

**Build from source** instead of pulling the image: layer the build override, which adds `build:` to
this folder — `docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build`
(with `COMPOSE_PROFILES=spotiflac`).

## Run standalone (dev / testing)

```bash
docker build -t spotiflac-sidecar ./sidecars/spotiflac

# Mount the SAME host path MusicHoarder uses for its download staging dir at the SAME container path
# the API sees (MusicEnricher__DownloadDirectory, e.g. /data/downloads).
docker run --rm -p 8000:8000 \
  -v /srv/musichoarder/downloads:/data/downloads \
  spotiflac-sidecar
```

## Optional: self-hosted backends & registries

Instead of the default community relay, point at your own instances:

- `SPOTIFLAC_TIDAL_CUSTOM_API` — a self-hosted hifi-api URL (forwarded to `tidal-web`'s `customEndpoint`)
- `SPOTIFLAC_QOBUZ_LOCAL_API_URL` — a local Qobuz-DL / `qobuz-rest-api` URL (forwarded to `qobuz-web`'s `customEndpoint`)
- `SPOTIFLAC_REGISTRIES` (or `MORNYE_REGISTRIES`) — comma-separated Mornye extension registry URLs; defaults to `https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/registry-unified.json`

## Notes

- **Write path is confined.** All writes are restricted to `SPOTIFLAC_STAGING_DIR` (default
  `/data/downloads`, which matches the API's `MusicEnricher__DownloadDirectory` in the self-host
  compose) and the filename is limited to a safe charset. If you run the API with a non-default
  download dir, set `SPOTIFLAC_STAGING_DIR` on the sidecar to match.
- **Pin the module.** `mornye` ships frequently (`v2.2.8`); bump `requirements.txt` deliberately
  and verify both the extension registry and a live track download.
- **Extension runtime dependencies.** `mornye` 2.x executes provider integrations (`qobuz-web`,
  `tidal-web`) as Node.js extensions and bootstraps signed gateway sessions via headless Chromium +
  Xvfb (`tini` runs as PID 1 to reap child processes). On first download after container start,
  session bootstrap takes ~15–25s; subsequent downloads reuse the persisted session (~5s).
- Amazon is out of scope (needs CENC decryption) — stick to Tidal/Qobuz (and Deezer if you want a third).
- **Liveness vs. provider readiness.** Docker/Swarm `HEALTHCHECK` polls `GET /live`, which only checks local process/runtime readiness (`node` installed) so upstream Tidal/Qobuz outages never cause Swarm to restart the container or block rollouts. `GET /health` probes upstream providers and returns `503` when zero lossless providers are reachable. After an acquire fails on the gateway session it reports every provider without a self-hosted backend as `session unavailable`, until an acquire through the gateway succeeds: the gateway's own status page stays green when it refuses only this server.
- **Runtime hooks.** The wrapper applies two targeted runtime patches to `mornye` / its `utilities`
  extension:
  1. **ISRC forwarding:** answers `IsrcHelper.get_isrc_async` with the ISRC MusicHoarder sent for
     that Spotify id so edition selection (`StreamingFlac:PreferExplicit`) doesn't lose the exact
     ISRC when third-party ISRC lookups come back empty.
  2. **HTTP/1.1 signed-session client:** wraps `signed_session_mobile.httpx` with a module-scoped
     proxy forcing `http2=False` (preserving all other `httpx.AsyncClient` kwargs) because
     Cloudflare rejects Python `h2` HTTP/2 fingerprints on the signed-session gateway with HTTP 403
     before session verification can run.
  Check both still apply when bumping `requirements.txt`.
