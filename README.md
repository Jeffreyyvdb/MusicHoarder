# MusicHoarder

**Fix your messy music library, then listen to it in an app for your phone and your desktop.**

[![CI](https://github.com/Jeffreyyvdb/MusicHoarder/actions/workflows/ci.yml/badge.svg)](https://github.com/Jeffreyyvdb/MusicHoarder/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

MusicHoarder is a self-hosted music library organizer and player. Point it at a folder full of
files like `track_047.mp3`, duplicate rips and missing artwork. It identifies each track by its
sound, agrees on the tags across several providers, and writes a clean copy to a second folder. It
never modifies your original files.

**[Try the live demo](https://musichoarder.app/login)** (read-only, no account needed) or
[run it yourself](#self-host).

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="frontend/static/screenshots/hero-dark.webp">
  <img alt="MusicHoarder on the desktop and on an iPhone: the Home page of a real library with recent albums and playlists, next to Now Playing with time-synced lyrics for Three Little Birds" src="frontend/static/screenshots/hero.webp">
</picture>

<sub>The screenshots show a real library of about 22,000 files.</sub>

> [!NOTE]
> MusicHoarder is under heavy development, and screens and features change from week to week. Read
> the [release notes](https://github.com/Jeffreyyvdb/MusicHoarder/releases) before you update,
> [back up your database](docs/SELF_HOSTING.md#backups), and
> [pin a version](docs/SELF_HOSTING.md#updating) if you want things to stay put.

## Listen

- Synced lyrics that follow the song, over its music video when there is one.
- Albums, artists, playlists, likes and listening stats, all from your own files. When the queue
  runs out, a radio continues with similar songs from your library.
- Install it from the browser, or use the [iPhone and Android app](mobile/README.md), which keeps
  playing on a locked phone. The iPhone app also plays downloaded music offline.
- Share a track or an album with a link, or invite people to listen to the parts of your library
  you choose.

![Three iPhone screens in dark mode: Home with recent albums and playlists, the album page of Exodus by Bob Marley & The Wailers, and Now Playing over the song's music video](frontend/static/screenshots/phone-listen.webp)

![Now Playing on the desktop: Three Little Birds by Bob Marley & The Wailers, with the current lyric line highlighted over the song's music video](frontend/static/screenshots/now-playing.webp)

## Organize

- **Identified by sound.** AcoustID fingerprints recognize a file whatever its name or tags say.
- **Tagged by consensus.** MusicBrainz, Spotify, Apple Music and Deezer each give their own answer.
  Agreement is accepted automatically, and conflicts go to your Inbox.
- **Whole albums.** Every album gets one identity, one cover and a full tracklist that marks the
  songs you are missing.
- **Best copy kept.** Duplicates are ranked by format, bitrate and tag quality.
- **Plain files.** The result is a normal folder of tagged files that Navidrome, Plex and Jellyfin
  can read.

![Tag review on the desktop: a file with a meaningless name, five providers' candidates for Africa by TOTO with a confidence for each, and the path the file will be written to](frontend/static/screenshots/inbox-review.webp)

![The Pipeline page: 21,938 source files, 19,924 in the library and 5,135 awaiting a decision, above a count for each stage from Scan to Library](frontend/static/screenshots/pipeline.webp)

## Grow

These features are optional, and downloads are off until you turn them on.

- Follow artists, subscribe to Spotify, Deezer and YouTube playlists, or paste a link.
- Sync your Spotify likes and playlists, and see which songs you already own.
- Download wishlisted songs through sources you configure, such as your own
  [slskd](https://github.com/slskd/slskd) instance or yt-dlp.

![The Discover page: Spotify's most followed playlists, each with a button to subscribe](frontend/static/screenshots/discover.webp)

## How it works

```
Source folder (read-only)
   → Scan          index the files and read their tags
   → Fingerprint   compute an audio fingerprint
   → Match         ask every provider which song it is
   → Decide        accept the consensus, or send the song to the Inbox
   → AI grade      optional: an LLM scores the match
   → Dedupe        keep the best copy
   → Library       write a tagged, organized copy to the destination folder
```

Your music files stay on your own disk. To identify songs and find artwork and lyrics,
MusicHoarder sends fingerprints and song details to the providers. Some optional features send
more: AI transcription, for example, uploads audio to the service you configure.

## Self-host

You need Docker. For a trial on your own machine, the compose file is enough:

```bash
mkdir musichoarder && cd musichoarder
curl -fsSLO https://raw.githubusercontent.com/Jeffreyyvdb/MusicHoarder/main/docker-compose.yml
docker compose up -d
```

1. Open `http://localhost:3000` and sign in as `owner@musichoarder.local`.
2. Get the sign-in link from the logs: `docker compose logs api | grep -i magic`.
3. Copy some music into `./music-source`. The next scan picks it up.

Add a free [AcoustID key](https://acoustid.org/new-application) in **Settings → Server → Keys and
integrations**. Without it, most songs land in the Inbox instead of matching automatically.

The [self-hosting guide](docs/SELF_HOSTING.md) covers real deployments: your own folders, a reverse
proxy, integrations, updates and backups.

## Develop

You need the .NET 11 SDK, Docker, Bun and `fpcalc`. This command starts the database, the API and
the web app:

```bash
dotnet run --project MusicHoarder.AppHost
```

| Folder | What it is |
| --- | --- |
| `MusicHoarder.Api` | ASP.NET Core API and the background workers that run the pipeline |
| `MusicHoarder.AppHost` | .NET Aspire host for local development, and the source of the compose files |
| `frontend` | SvelteKit web app |
| `mobile` | Capacitor app for iOS and Android |

[CONTRIBUTING.md](CONTRIBUTING.md) covers setup, checks, commit messages and releases. Report
vulnerabilities as described in [SECURITY.md](SECURITY.md).

## Credits and license

MusicHoarder is available under the [MIT License](LICENSE).

- Discover reads its playlists from [mackorone](https://github.com/mackorone)'s
  [Spotify Playlist Archive](https://github.com/mackorone/spotify-playlist-archive-2) (MIT).
- The hidden hardware skin is a port of [SPEC-01](https://github.com/shuding/spec-01) (MIT) by
  [Shu Ding](https://github.com/shuding), built on Vercel's [UI SDK](https://ui-sdk.dev). It
  includes IBM Plex Mono (OFL 1.1) and IBM Carbon icon paths (Apache-2.0). Each license sits beside
  the files it covers in `frontend/src/lib/hardware/`.
