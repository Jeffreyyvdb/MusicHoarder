# Self-hosting MusicHoarder

This guide covers running MusicHoarder on your own hardware — a homelab box, a NAS (TrueNAS,
Synology, Unraid), or any host with Docker. It uses the **prebuilt images** published to GHCR,
so you don't need a repo checkout or any build toolchain.

> TLS / reverse proxy is intentionally **out of scope** for this app. MusicHoarder serves plain
> HTTP; put it behind your own reverse proxy (Traefik, Caddy, Nginx Proxy Manager, your NAS's
> built-in proxy, …) and point `PUBLIC_BASE_URL` at the external URL.

## Zero-config trial (prebuilt images)

Trying MusicHoarder on your own machine needs **one file and no configuration** — every setting
has a working localhost default:

```bash
mkdir musichoarder && cd musichoarder
curl -fsSLO https://raw.githubusercontent.com/Jeffreyyvdb/MusicHoarder/main/docker-compose.yml
docker compose up -d
```

Then create your admin account right in the browser (no email server or container log access needed):

1. Open `http://localhost:3000` (it redirects to `/login` and shows **Create admin account**).
2. Enter your email address, an optional display name, and a password (at least 12 characters), then click **Create admin account**.
3. You land directly in MusicHoarder — click **Scan library** or **Instance settings** from the empty library screen to start organizing your music.

Two empty directories, `./music-source` and `./music-destination`, are created next to the
compose file (run `mkdir music-source music-destination` yourself first if you want to control
their ownership). Drop music files into `./music-source` and they're picked up by the automatic
scan (or click **Scan** in the UI).

## Real deployment

For anything beyond a same-machine trial, add an `.env` next to the compose file, set the
five **Core** bootstrap values (see [Tier 1](#tier-1-container-bootstrap-and-stack-settings-env)
below), and start the stack once:

```bash
curl -fsSL https://raw.githubusercontent.com/Jeffreyyvdb/MusicHoarder/main/.env.example -o .env
nano .env   # set POSTGRES_PASSWORD, MUSIC_SOURCE_PATH, MUSIC_DESTINATION_PATH, PUBLIC_BASE_URL
docker compose up -d
```

Once signed in, configure API keys and integrations live in **Settings → Server → Keys and
integrations** (AcoustID, Resend email, AI quality grading, AI lyrics transcription/translation,
Navidrome) and **Settings → Sources** (Spotify app credentials and YouTube cookies) — no container
restart required.

The stack starts three containers: PostgreSQL, the API (`api`), and the frontend.
Migrations apply automatically on first boot.

- Frontend (the web UI): `http://<host-ip>:3000`
- API: `http://<host-ip>:5050`

Point your reverse proxy at the frontend (`:3000`).

> The official images are **public**, so no GitHub login or token is needed to pull them. (Only
> relevant if you publish your own *private* fork: then `docker login ghcr.io` first.)

### Verifying images

Every official container image (`api`, `frontend`, `api-base`, and `spotiflac`) is published with a
GitHub build provenance attestation stored in both GitHub and GHCR. With the
[GitHub CLI](https://cli.github.com/), verify an image before deploying:

```bash
gh attestation verify oci://ghcr.io/jeffreyyvdb/musichoarder/api:latest --owner Jeffreyyvdb
gh attestation verify oci://ghcr.io/jeffreyyvdb/musichoarder/frontend:latest --owner Jeffreyyvdb
gh attestation verify oci://ghcr.io/jeffreyyvdb/musichoarder/api-base:latest --owner Jeffreyyvdb
gh attestation verify oci://ghcr.io/jeffreyyvdb/musichoarder/spotiflac:latest --owner Jeffreyyvdb
```

Replace `:latest` with any pinned version tag (e.g. `:2.5.1` or `:edge`) or immutable `@sha256:...`
digest. The spotiflac image has no `:edge` tag; its
`:latest` follows `main`. The command confirms the image digest, source repository, and workflow that built it.

## Configuration

MusicHoarder splits configuration into two tiers. See [`.env.example`](../.env.example) for the
annotated source of truth.

- **Tier 1 — Container bootstrap and stack settings (`.env`)**: infrastructure, host paths,
  volume mounts, download/sync stack features, and telemetry needed when containers start.
- **Tier 2 — Runtime integrations (Settings UI, with optional `.env` pinning)**: API keys and
  service connections managed live in **Settings → Server → Keys and integrations**
  (`/settings?tab=instance`) and **Settings → Sources** (`/settings?tab=sources`). Changes saved
  in the UI take effect immediately without restarting containers. If you prefer GitOps or
  declarative Portainer stacks, uncomment any Tier 2 variable in `.env` — environment values take
  precedence and render read-only in the UI.

Nothing is strictly required for a localhost trial — every value defaults. The first five
(**Core**) must be set for any real deployment.

### Tier 1: Container bootstrap and stack settings (`.env`)

#### Core bootstrap values

| Variable | Default | Purpose |
|----------|:-------:|---------|
| `POSTGRES_PASSWORD` | `musichoarder-dev` | Password for the bundled Postgres. Trial default is OK only because Postgres isn't published on the host; use a long random string for real installs. |
| `MUSIC_SOURCE_PATH` | `./music-source` | Host path to your existing library. Mounted **read-only**; never modified. |
| `MUSIC_DESTINATION_PATH` | `./music-destination` | Host path where the cleaned, organized copy is written. |
| `OWNER_EMAIL` | `owner@musichoarder.local` | Leave it unset to create the admin account in the browser. Setting it turns that screen off: the first sign-in for this address is then a magic link. It also replaces the admin email on restart. |
| `PUBLIC_BASE_URL` | `http://localhost:3000` | The external URL you reach the app at (used for magic links + Spotify redirects). Set for LAN/proxy access. |

#### Optional server and stack features

| Variable | Default | Purpose |
|----------|:-------:|---------|
| `MUSICHOARDER_VERSION` | `latest` | Pin a release (`2`, `2.5`, `2.5.1`) instead of `latest`. See [Updating](#updating). |
| `DEMO_USER_EMAIL` | `demo@musichoarder.local` | Read-only demo account address. |
| `PUID` / `PGID` | — (root) | Run the API as this user and group instead of root. Every writable mount (the destination library, `musichoarder-dpkeys`, `musichoarder-playlist-covers`, downloads, `musichoarder-content` and `musichoarder-synced-source` volumes, a Soulseek downloads dir) must already belong to that user: nothing changes owners for you. Leave empty on an existing install unless you `chown` those first. |
| `AUTO_SCAN_INTERVAL_MINUTES` | `15` | How often the source library is re-scanned so newly copied files are picked up without clicking Scan. `0` disables it. |
| `SCAN_SETTLE_SECONDS` | `60` | How long a file must sit untouched before a scan will index it, so a scan landing mid-copy doesn't index a half-written file. `0` disables the guard. |
| `STREAM_CACHE_MAX_MB` | `8192` | Most disk space, in MB, for songs decoded for players that cannot play the original file (Opus on an iPhone). A four-minute song takes 46 MB until it is evicted, least recently played first. It lives inside the API container, always leaves 5 GB of the disk free, and is emptied on restart. `0` turns it off, which limits how many people can listen that way at once. |
| `ENABLE_BUILD_NEEDS_REVIEW` | `false` | When `true`, also writes "needs review" tracks into the destination folder. |
| `LIBRARY_PATH_TEMPLATE` | — (`Artist/2024 - Album/01 - Title.flac`) | How folders and files in the destination are named. See [Folder and file names](#folder-and-file-names). |
| `STORAGE_MODE` | `Folders` | `Folders` writes tagged copies into `MUSIC_DESTINATION_PATH`; `Hosted` stores each download once in the content store with tags in Postgres (for instances without a folder-reading media server). In `Hosted`, accounts share stored files: a song also moves to a better file of the same recording once the instance has one. |
| `ENABLE_AUDIO_ASSET_ADOPTION` | `false` | When `true`, adopts existing source files into the content store without moving or modifying them. |
| `AUDIO_ASSET_ADOPTION_CONCURRENCY` | `2` | Worker concurrency for audio asset adoption. |
| `ENABLE_WISHLIST_DOWNLOADS` | `false` | Enables wishlist downloads in the UI and worker pipeline. |
| `AUTO_DOWNLOAD_WISHLIST` | `false` | Automatically downloads newly wishlisted tracks in the background (requires `ENABLE_WISHLIST_DOWNLOADS=true`). |
| `DOWNLOAD_PROVIDER_1` / `DOWNLOAD_PROVIDER_2` / `DOWNLOAD_PROVIDER_3` / `DOWNLOAD_PROVIDER_4` | `spotiflac`, `slskd`, `yt-dlp`, — | Ordered wishlist download fallback chain. Unconfigured providers are skipped; leave a slot blank to drop it. |
| `SLSKD_URL` / `SLSKD_API_KEY` | — | REST endpoint and API key for your self-hosted [slskd](https://github.com/slskd/slskd) instance. |
| `SLSKD_DOWNLOADS_HOST_PATH` | `/dev/null` | Host bind mount for slskd's completed-downloads directory. |
| `SLSKD_DOWNLOADS_DIR` | `/data/slskd-downloads` | Container path where the slskd completed-downloads directory is mounted. |
| `YTDLP_COOKIES_HOST_PATH` | `/dev/null` | Host bind mount for a YouTube `cookies.txt` file (mounted read-only at `/data/cookies/youtube.txt`). You can also upload YouTube cookies at runtime in **Settings → Sources**. |
| `YTDLP_COOKIES_PATH` | — | Container path to a yt-dlp cookies file (e.g. `/data/cookies/youtube.txt`) when using a host bind mount. |
| `YTDLP_EXTRA_ARGS` | — | Extra CLI flags passed to `yt-dlp` (e.g. proxy or extractor args). |
| `COMPOSE_PROFILES` | — | Set to `spotiflac` to start the optional streaming-FLAC sidecar service. |
| `SPOTIFLAC_SIDECAR_URL` | — | Internal URL of the streaming-FLAC sidecar (e.g. `http://spotiflac:8000`). |
| `SPOTIFLAC_VERSION` | `latest` | Pin the `spotiflac` sidecar image tag independently of `MUSICHOARDER_VERSION`. |
| `SPOTIFLAC_TIDAL_CUSTOM_API` / `SPOTIFLAC_QOBUZ_LOCAL_API_URL` / `SPOTIFLAC_REGISTRIES` | — | Optional self-hosted Tidal/Qobuz backends or extension registry URLs for the `spotiflac` sidecar. |
| `SYNC_MODE` | `Off` | Instance-to-instance sync mode: `Off`, `Push`, or `Receive`. |
| `SYNC_API_KEY` / `SYNC_REMOTE_URL` | — | Shared secret and receiver API origin (`https://…`) for instance sync. |
| `SYNC_SOURCE_DIR` | `/data/synced-source` | Container path where a `Receive` instance stores synced source files. |
| `LASTFM_API_KEY` / `LASTFM_API_SECRET` | — | Last.fm scrobbling. Can also be filled in under **Settings**; a value here wins and locks the field. |
| `APNS_TEAM_ID` / `APNS_KEY_ID` / `APNS_PRIVATE_KEY` / `APNS_BUNDLE_ID` | — / `com.musichoarder.app` | Notifications for the iPhone app, for an operator who builds the app under their own Apple developer team. See [`mobile/README.md`](../mobile/README.md#notifications). Blank → the app gets none; browsers are unaffected. |
| `PUBLIC_ANALYTICS_ENABLED` | — | `false` turns all usage analytics off, whatever the Umami variables say. Blank leaves it on where they are set. |
| `PUBLIC_UMAMI_SRC` / `PUBLIC_UMAMI_WEBSITE_ID` / `PUBLIC_UMAMI_RECORDER_SRC` | — | Optional self-hosted Umami analytics script URL, website ID, and session recorder URL. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` / `OTEL_EXPORTER_OTLP_PROTOCOL` / `OTEL_EXPORTER_OTLP_HEADERS` | — / `grpc` / — | Optional OpenTelemetry export to any OTLP receiver. Blank endpoint → off. |
| `PUBLIC_LOOPING_URL` | — | Optional [Looping](https://github.com/Jeffreyyvdb/looping) problem-report inbox origin. Blank loads nothing. |
| `WEBMCP_ORIGIN_TRIAL_TOKEN` | — | Optional Chrome origin-trial token for WebMCP, registered for your instance's origin. Lets an AI agent in Chrome search, play and manage playlists in an open MusicHoarder tab. |

#### Folder and file names

`LIBRARY_PATH_TEMPLATE` is one template for the whole path below the destination folder. Each `/` starts a new folder, the last part is the file name, and the extension is added for you. An admin can also set it under **Settings → Library output**, with a live preview and without a restart. That choice overrides the variable.

| Template | Result |
|---|---|
| `{albumartist}/[{year} - ]{album}/[[{disc}-]{track} - ]{title}` (the default) | `Artist/2024 - Album/01 - Title.flac` |
| `{albumartist}/[{year} - ]{album}/{title}` | `Artist/2024 - Album/Title.flac` |
| `{albumartist}/{album}[ ({year})]/[{track:000}. ]{artist} - {title}` | `Artist/Album (2024)/001. Artist - Title.flac` |

- The placeholders are `{albumartist}`, `{album}`, `{year}`, `{disc}`, `{track}`, `{title}` and `{artist}` (the track's own artist). `{disc}` has a value only on albums with more than one disc.
- A part in `[ ]` is left out when a value in it is missing. `{year}`, `{disc}` and `{track}` must be in `[ ]`, because not every track has them.
- `{track}` has two digits. `{track:000}` has three. `{disc}` takes the same form.
- `\[`, `\]`, `\{` and `\}` write those characters themselves.
- The folders need `{albumartist}` and `{album}`, and can also use `{year}`. The other placeholders work only in the file name, so that an album stays in one folder. The file name needs `{title}`.
- When two tracks would get the same path, one of them gets its track number in front, or a counter such as `(2)`.

After a change, the next library build moves the files already in the destination to their new paths. It takes an album's cover along, removes folders that are then empty, and does not change or overwrite any file. Other files you put in an album folder stay where they are. A newly built track does replace a file that is already at its exact path and that MusicHoarder does not know, as it always has, so that a new database can take over an existing library folder.

### Tier 2: Runtime integrations (Settings UI, with optional `.env` pinning)

Leave these commented out in `.env` to manage them live in the web UI without restarting
containers. Uncommenting a variable in `.env` pins that field read-only in Settings and overrides
any value saved in the database.

| Variable | Default | Managed in Settings UI | Purpose |
|----------|:-------:|------------------------|---------|
| `SOURCE_DIRECTORY` | `/music/source` | **Setup wizard** (`/setup`) & **Sources** (`?tab=sources`) | In-container path to the source music folder scanned for audio files. |
| `DESTINATION_DIRECTORY` | `/music/destination` | **Setup wizard** (`/setup`) & **Output** (`?tab=output`) | In-container path where the organized, tagged library is written. |
| `DOWNLOAD_DIRECTORY` | `/data/downloads` | **Setup wizard** (`/setup`) & **Sources** (`?tab=sources`) | In-container staging folder for wishlist downloads. |
| `ACOUSTID_API_KEY` | — | **Server → Keys and integrations** (`?tab=instance`) | Audio-fingerprint identification. Strongly recommended (see below). |
| `RESEND_API_KEY` | — | **Server → Keys and integrations** (`?tab=instance`) | Send magic-link sign-in emails via Resend. Blank → link printed to API logs. |
| `RESEND_FROM_ADDRESS` | `noreply@musichoarder.local` | **Server → Keys and integrations** (`?tab=instance`) | Verified sender address for Resend magic-link emails. |
| `QUALITY_GRADING_API_KEY` | — | **Server → Keys and integrations** (`?tab=instance`) | API key for optional AI quality grading (OpenAI-compatible). |
| `QUALITY_GRADING_BASE_URL` | `https://openrouter.ai/api/v1` | **Server → Keys and integrations** (`?tab=instance`) | OpenAI-compatible base URL for AI quality grading (also reused by lyrics cleanup/translation). |
| `QUALITY_GRADING_MODEL` | `qwen/qwen4-35b-a3b` | **Server → Keys and integrations** (`?tab=instance`) | Model ID used for AI quality grading. |
| `LYRICS_TRANSCRIPTION_API_KEY` | — | **Server → Keys and integrations** (`?tab=instance`) | AI lyrics transcription + sync. **Blank → the feature is hidden in the UI.** Groq recommended. |
| `LYRICS_TRANSCRIPTION_BASE_URL` | `https://api.groq.com/openai/v1` | **Server → Keys and integrations** (`?tab=instance`) | OpenAI-compatible Whisper transcription endpoint. |
| `LYRICS_TRANSCRIPTION_MODEL` | `whisper-large-v3` | **Server → Keys and integrations** (`?tab=instance`) | Whisper model ID for audio transcription. |
| `LYRICS_TRANSCRIPTION_LLM_MODEL` | `google/gemini-2.5-flash-lite` | **Server → Keys and integrations** (`?tab=instance`) | Optional cleanup LLM for songs with no existing lyrics (reuses AI grading credentials). |
| `LYRICS_GEMINI_API_KEY` | — | **Server → Keys and integrations** (`?tab=instance`) | Optional. Transcribes songs that have no official lyrics with Gemini Transcribe, with Whisper as the fallback. Sends their audio to Google, billed at about $0.19 per audio hour (December 2026). Needs `LYRICS_TRANSCRIPTION_API_KEY` too. |
| `LYRICS_TRANSLATION_MODEL` | `google/gemini-3.8-flash` | **Server → Keys and integrations** (`?tab=instance`) | Model ID for on-demand lyrics translation and romanization (reuses AI grading credentials). |
| `NAVIDROME_URL` / `NAVIDROME_USERNAME` / `NAVIDROME_PASSWORD` | — | **Server → Keys and integrations** (`?tab=instance`) | Two-way song like/star sync over Navidrome's Subsonic API. |
| `SPOTIFY_CLIENT_ID` / `SPOTIFY_CLIENT_SECRET` | — | **Sources** (`?tab=sources`) | Spotify metadata enrichment and OAuth. |

## First login

On a fresh deployment, MusicHoarder opens directly to a browser-based **Create admin account**
screen — no Resend API key or terminal log access is required:

> Whoever opens this screen first becomes the admin. On an instance the internet can reach, create
> the account before you expose it, or set `OWNER_EMAIL`, which turns the screen off.

Open the frontend at your URL and create the account as in the trial steps above.

On subsequent visits (including over plain HTTP on a local network), `/login` offers an **Email
link / Password** switcher so both password-based and passwordless accounts can sign in directly.
You can also enroll a **passkey** under **Settings → Account** (when served over HTTPS) or use
**magic-link** sign-in:

- If you configure Resend in **Settings → Server → Keys and integrations** (or pin
  `RESEND_API_KEY`), magic links are delivered by email.
- If Resend is not configured, requesting a magic link writes the one-time URL to the API logs as a
  fallback:

  ```bash
  docker compose logs api | grep -i magic
  ```

### Rotating or recovering a local password

- **Change or remove a password**: Signed-in admins and members can set, rotate (optionally signing
  out other active sessions), or remove their local password under **Settings → Account →
  Password**. Removing it asks for the current password, unless you signed in within the last 15
  minutes, and requires at least one enrolled passkey or a configured Resend
  email sender so you cannot lock yourself out.
- **Admin password recovery**: If you forget your password, select **Email link** on `/login` and
  request a magic link for your admin email. When Resend is configured, open the emailed link; when
  Resend is not configured, copy the one-time URL from `docker compose logs api | grep -i magic`,
  open it in your browser, and enroll a passkey under **Settings → Account** if this server has no
  email delivery. Then remove the forgotten password within 15 minutes of signing in, and set a new
  one.

There's also a read-only **demo** account (`DEMO_USER_EMAIL`) reachable via the "Try the demo"
button. It shows what an invited member who may request music gets, without chats or Following, and
cannot change anything.

## Behind your reverse proxy

The app speaks plain HTTP only — TLS is your proxy's job. Typical setup:

- Route your chosen hostname → `http://<host-ip>:3000` (the frontend).
- Set `PUBLIC_BASE_URL` to that external `https://…` URL.

The frontend proxies all API calls to the backend over the internal Docker network, so you do
**not** need to expose or proxy `:5050` publicly. (It's published on the host for convenience and
debugging; you can remove that port mapping if you don't want it reachable.)

For **LAN-only** use without a proxy, set `PUBLIC_BASE_URL=http://<host-ip>:3000` and browse to
that address directly. Some features that depend on HTTPS (e.g. passkeys, certain OAuth flows)
are limited over plain HTTP.

When `PUBLIC_BASE_URL` is `https://…`, session cookies are marked Secure, so signing in only works
over HTTPS: if you also reach the same instance over plain HTTP (a LAN address, say), you won't stay
signed in there. For LAN-only use, set `PUBLIC_BASE_URL` to the `http://` address as above.

## Portainer / TrueNAS / Synology

Rather than an `.env` file, these UIs let you paste a Compose stack and set the variables in the
web form:

1. Create a new **Stack** (Portainer) / **Custom App** (TrueNAS SCALE) / **Project** (Synology
   Container Manager).
2. Paste the contents of `docker-compose.yml`.
3. Add the same environment variables from the table above in the UI's env section.
4. Make sure `MUSIC_SOURCE_PATH` / `MUSIC_DESTINATION_PATH` point at real dataset/share paths the
   container can read/write (see Troubleshooting).
5. Deploy.

### Advanced API settings

The API reads these settings from its own environment. The compose file does not pass them through,
so add them under `environment:` on the API service to change them.

| Variable | Default | Purpose |
|----------|:-------:|---------|
| `MusicEnricher__AutoStartPipeline` | `true` | Runs the processing steps (fingerprint, match, build) automatically. With `false`, files are still indexed, and you start the heavy steps by hand. |
| `MusicEnricher__SmbConcurrency` | `8` | How many files the API reads from the source share at once. |
| `MusicEnricher__EnrichmentWorkerConcurrency` | `6` | How many songs are matched at once. |
| `MusicEnricher__EnableAppleMusicLyrics` | `true` | Asks Apple Music for synced lyrics when LRCLIB has none, through the unofficial third-party Paxsenix proxy. The iTunes search receives the song's title and artist, and Paxsenix receives only the Apple catalog ID. |
| `MusicEnricher__EnableGeniusLyrics` | `false` | Falls back to Genius's plain lyrics. Genius refuses datacenter addresses, so turn it on only where the server reaches genius.com. |

## Optional integrations

- **AcoustID** — identifies tracks by their actual audio. Get a free key at
  <https://acoustid.org/new-application> and enter it in **Settings → Server → Keys and
  integrations** (or pin `ACOUSTID_API_KEY`). Without it, most tracks land in the review queue
  rather than matching automatically.
- **Spotify** — register an app at <https://developer.spotify.com/dashboard>, enter the Client ID
  and Client Secret in **Settings → Sources** (or pin `SPOTIFY_CLIENT_ID` / `SPOTIFY_CLIENT_SECRET`),
  and add the redirect URI `<PUBLIC_BASE_URL>/api/spotify/callback` in the Spotify dashboard.
- **AI quality grading** — configure an OpenAI-compatible endpoint (OpenRouter by default) in
  **Settings → Server → Keys and integrations** (or pin `QUALITY_GRADING_*`) to let an LLM grade
  match/metadata quality for triage.
- **AI lyrics transcription & translation** — configure a transcription API key in **Settings →
  Server → Keys and integrations** (or pin `LYRICS_TRANSCRIPTION_API_KEY`) to enable, in a track's
  **Lyrics** tab, transcribing the audio into synced lyrics (for songs LRCLIB has none for) and
  comparing them side-by-side with LRCLIB, then choosing which version the player shows **and
  embeds into the file**. The transcription feature is **hidden until the key is set**.
  [**Groq**](https://console.groq.com) is recommended (fast, cheap, has a free tier): the compose
  defaults already point at `https://api.groq.com/openai/v1` and `whisper-large-v3`. Songs that
  *do* have LRCLIB lyrics are timed by deterministic forced alignment (no LLM); songs with *no*
  lyrics at all optionally use a fast cleanup LLM (`LYRICS_TRANSCRIPTION_LLM_MODEL`) via the AI
  grading credentials. On-demand lyrics translation and romanization also reuse the AI grading
  credentials with `LYRICS_TRANSLATION_MODEL` (default `google/gemini-3.8-flash`).
  A Google Gemini API key (`LYRICS_GEMINI_API_KEY`) is an optional extra. Songs with no official
  lyrics then go to Gemini Transcribe, which gets more sung words right than Whisper, and Whisper
  takes over when Gemini is busy. Google bills it per audio hour, and does not allow its free tier
  for an app you offer to people in the EEA, Switzerland or the UK.
  The background transcription defaults are sized for Groq's free tier (10 requests a minute, 100 a
  day, 30 minutes of audio an hour, 2 hours a day) and leave a share of each limit for runs you start
  by hand.
- **Navidrome** — two-way song like/star sync over Navidrome's Subsonic API. Enter your server
  URL, username, and password in **Settings → Server → Keys and integrations** (or pin
  `NAVIDROME_URL`, `NAVIDROME_USERNAME`, and `NAVIDROME_PASSWORD`).
- **Umami analytics** — set `PUBLIC_UMAMI_SRC` (full `…/script.js` URL) and
  `PUBLIC_UMAMI_WEBSITE_ID` to load a self-hosted Umami tracker. It counts page views, every button
  and what people get done, without ids, names or searches (see `frontend/README.md`, "Analytics").
  `PUBLIC_ANALYTICS_ENABLED=false` turns all of it off for the instance; anyone can turn it off for
  their own browser under **Settings → Preferences → Privacy**.
- **OpenTelemetry (logs, traces, metrics)** — off by default; the app's logs still go to
  `docker compose logs`. To keep them searchable, set `OTEL_EXPORTER_OTLP_ENDPOINT` to any OTLP
  receiver you run. The smallest option is one container of the standalone
  [Aspire dashboard](https://aspire.dev/dashboard/standalone/) (it keeps data in memory). A
  Grafana stack (Loki, Tempo, Prometheus) or a hosted service works the same way. For an
  HTTP-only receiver, set `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`; put an API key in
  `OTEL_EXPORTER_OTLP_HEADERS` (`key=value`, comma-separated). The receiver must be reachable from
  the containers, for example as another service in the same compose project.
- **Soulseek via slskd** — MusicHoarder can use a [slskd](https://github.com/slskd/slskd) instance
  **you run and manage yourself** as a wishlist download source (tried before yt-dlp) and for
  manual per-track/album quality upgrades. MusicHoarder never joins the Soulseek network itself —
  it only calls slskd's REST API. Set `SLSKD_URL` (e.g. `http://slskd:5030`), `SLSKD_API_KEY`
  (an entry under slskd's `web.authentication.api_keys`), and bind slskd's **completed-downloads
  directory** into the api container read-write via `SLSKD_DOWNLOADS_HOST_PATH` (it's mounted at
  `/data/slskd-downloads`; finished files are moved out of it into the normal download staging
  dir, so it stays a transient staging area). All three unset → the integration is off and the
  provider chain quietly falls through to yt-dlp. Etiquette: share a folder in your slskd config —
  zero-share accounts get queued or banned by many peers — and leave MusicHoarder's built-in
  search rate limit alone unless you know why you're raising it.
- **Clean edits are replaced automatically** — MusicHoarder compares each built song with the free
  iTunes and Deezer previews of its clean and explicit editions. When a song it downloaded turns out
  to be the clean edit, or has muted words, it looks for the explicit original through your download
  chain and replaces the file once a copy passes the same comparison. A lossless file is only
  replaced by a lossless one, so yt-dlp serves lossy songs only. Songs from your own source library
  are reported but never replaced. Toggle **Automatic replacement** on the **Clean edits** page, or
  set `MusicEnricher__EnableAutomaticExplicitUpgrades=false` on the API to change the default.
- **Streaming-FLAC acquisition (`spotiflac`)** — *legally grey, off by default.* MusicHoarder can
  fetch true-lossless FLAC for wishlist downloads via an **acquisition sidecar** (a small FastAPI
  wrapper around the [`mornye`](https://pypi.org/project/mornye/) module, in
  [`sidecars/spotiflac/`](../sidecars/spotiflac/)). It relays through third-party servers to pull
  lossless audio without a streaming account, which is against those services' terms — enable it only
  where that's acceptable to you. MusicHoarder never talks to a streaming service directly and nothing
  about the sidecar is compiled into its image; it calls the sidecar's HTTP API as an opaque endpoint,
  exactly like slskd. The sidecar service already ships in `docker-compose.yml` **behind a Compose
  profile**, so enabling it is pure `.env` — no compose editing (works even for a read-only
  Git-synced compose). Set: `COMPOSE_PROFILES=spotiflac` (starts the sidecar container, pulled from
  GHCR) and `SPOTIFLAC_SIDECAR_URL=http://spotiflac:8000`, then `docker compose up -d`. The
  download chain already leads with `spotiflac` by default (`spotiflac` → `slskd` → `yt-dlp`), so no
  `DOWNLOAD_PROVIDER_*` change is needed. Leave `COMPOSE_PROFILES` unset and the sidecar never starts and the provider
  reports "not found", so it's inert for everyone who doesn't opt in. The sidecar shares the API's
  download staging volume at the same path, so the FLAC it writes is visible to the API. A track with
  no lossless source upstream falls through to slskd/yt-dlp. So does every track while the sidecar is
  unreachable or has no session with its gateway; it is offered those again later. You can point it at self-hosted Tidal/Qobuz backends
  (`SPOTIFLAC_TIDAL_CUSTOM_API` / `SPOTIFLAC_QOBUZ_LOCAL_API_URL`) instead of its built-in community
  relay — see [`sidecars/spotiflac/README.md`](../sidecars/spotiflac/README.md). The sidecar fetches
  exactly the Spotify edition it's given, so when a track is a clean edit (words muted) and Spotify
  also carries its explicit edition (same title, artists and length), MusicHoarder hands the sidecar
  the explicit one. This needs Spotify app credentials; set `StreamingFlac__PreferExplicit=false` on
  the API to keep the edition as requested.
- **Instance sync** — one MusicHoarder (e.g. your homelab) can push every finished track to
  another (e.g. a public VPS) over plain HTTPS: after a track's library build completes, the
  pusher asks the receiver "do you have this track, at what quality?" (by audio fingerprint /
  AcoustID / MusicBrainz id — never by database id) and uploads only when the receiver is missing
  it or holds a worse copy; better copies replace the receiver's file **in place**, preserving its
  track id so stream URLs keep working. Generate one shared key with `openssl rand -base64 48`,
  then on the receiver set `SYNC_MODE=Receive` + `SYNC_API_KEY=<key>`; on the pusher set
  `SYNC_MODE=Push`, `SYNC_API_KEY=<key>`, and `SYNC_REMOTE_URL=https://<receiver-api-origin>`.
  The receive endpoints answer 404 unless `SYNC_MODE=Receive`, so the surface is invisible
  everywhere else; failed pushes retry with backoff automatically.

## Updating

```bash
docker compose pull
docker compose up -d
```

Pulls the newest images and recreates the containers. Database migrations apply automatically on
startup.

Releases are cut at most **once a week**, so `latest` changes at most weekly — safe to auto-update
with Watchtower or similar. What changed is on the
[Releases page](https://github.com/Jeffreyyvdb/MusicHoarder/releases). To control what you get,
set `MUSICHOARDER_VERSION` in `.env` (no leading `v`):

| `MUSICHOARDER_VERSION` | You get |
|------------------------|---------|
| `latest` (default) | Every release |
| `2` | Every release in 2.x — fixes and features, never a breaking change |
| `2.5` | Fixes to 2.5 only |
| `2.5.1` | Exactly that release; never changes |
| `edge` | Every change merged to `main`, unreleased. What the maintainer runs; not recommended |

## Backups

These named volumes hold state worth backing up:

- **`postgres-data`** — your catalog: scan results, matches, review decisions, lyrics. Back this
  up with a dump:

  ```bash
  docker compose exec -T postgres sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" pg_dump -U postgres musichoarderdb' > backup.sql
  ```

- **`musichoarder-dpkeys`** — the DataProtection keys that sign session cookies and encrypt the
  Spotify credentials stored in the database. Losing it logs everyone out and disconnects Spotify
  (sign in and connect again); it's not catastrophic, but persisting it keeps both across restarts.
  Back it up next to the database, but keep the two apart: a database dump alone holds no usable
  Spotify token.
- **`musichoarder-playlist-covers`** — the covers people uploaded for their playlists. The database
  only holds their paths.
- **`musichoarder-downloads`** — songs downloaded for you. They were never in your source folder.
- **`musichoarder-content`** — every song, when `STORAGE_MODE=Hosted`.
- **`musichoarder-synced-source`** — songs received from another server, when `SYNC_MODE=Receive`.

Your **source** library is read-only and never touched. The **destination** library can
be rebuilt for the songs that came from it. A downloaded or received song can only be rebuilt from
the volumes above, so back up the destination too if you don't back those up.

## Build from source

If you'd rather build the images locally instead of pulling them, grab a checkout of the repo and
layer the build override:

```bash
git clone https://github.com/Jeffreyyvdb/MusicHoarder.git
cd MusicHoarder
cp .env.example .env   # fill it in
docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build
```

## Troubleshooting

- **`denied` / `unauthorized` when pulling** — the official images are public, so this shouldn't
  happen for them. If you're pulling a *private* fork of the images, `docker login ghcr.io` with a
  `read:packages` token first, or build from source.
- **Tracks stuck in "Needs review"** — set `ACOUSTID_API_KEY`. Without fingerprint
  identification, the pipeline can't confidently match most tracks.
- **Logged out after every restart** — the `musichoarder-dpkeys` volume isn't persisting. Make
  sure it's a named volume (it is in the shipped compose) and not being recreated.
- **Postgres auth failures after setting `POSTGRES_PASSWORD`** — Postgres only reads the
  password at first boot; it's baked into the `postgres-data` volume. If you trialed with the
  default and then set a real password, either run
  `docker compose exec postgres psql -U postgres -c "ALTER USER postgres PASSWORD '<new>';"`
  before changing `.env`, or wipe the volume (`docker compose down -v` — destroys the catalog).
- **Permission errors on the music mounts** — the container must be able to *read* the source and
  *write* the destination. On a NAS, check the dataset/share ownership and ACLs for the user the
  container runs as. The source mount is read-only by design (`:ro`).
- **Nothing happens after a scan** — check `docker compose logs api`; `fpcalc`
  (Chromaprint) is baked into the image, so fingerprinting works out of the box, but very large
  libraries take time. The processing pipeline runs in the background.
- **Spotify login fails** — the redirect URI in the Spotify dashboard must exactly match
  `<PUBLIC_BASE_URL>/api/spotify/callback`, and `PUBLIC_BASE_URL` must be the URL you actually
  visit.

## See also

- Maintainer release pipeline and zero-downtime (Docker Swarm) notes:
  [Releases and deployment](../CONTRIBUTING.md#releases-and-deployment) in `CONTRIBUTING.md`.
