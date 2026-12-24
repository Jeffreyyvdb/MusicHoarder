## MusicHoarder Frontend

SvelteKit + Bun app. Backend traffic is routed through the same-origin proxy at `/api/mh/[...path]` to the .NET API so the browser never needs CORS.

## Run with Aspire (recommended)

From the repository root:

```bash
dotnet run --project MusicHoarder.AppHost
```

Aspire starts:

- `MusicHoarder.Api` (backend API)
- `frontend` (SvelteKit via Bun — `AddViteApp(...).WithBun()`)
- PostgreSQL

AppHost also sets `Frontend__PublicBaseUrl` on the API so that after Spotify OAuth (callback hits the API), users are redirected back to the SvelteKit app instead of seeing raw JSON.

## Frontend API routing

The frontend proxies backend requests through:

- `/api/mh/[...path]` → `.NET API`

The proxy (`src/routes/api/mh/[...path]/+server.ts`) resolves the backend base URL in this order:

1. `MUSICHOARDER_API_URL`
2. Aspire-discovery variables like `services__musichoarder-api__http__0`
3. Fallback: `http://localhost:5107`

## Demo access

There is no frontend-only demo. To showcase the product, use the **API-backed demo
account**: the `/login` page's "Try the demo" button calls `POST /api/auth/demo-login`,
which starts a real read-only session backed by a seeded `Demo` user in the database.
All data comes from the backend API — `MUSICHOARDER_API_URL` (or Aspire discovery) is
always required. API failures are surfaced as UI errors.

## Analytics (optional)

Usage analytics go to a self-hosted [Umami](https://umami.is) (3.1 or later). They run only where `PUBLIC_UMAMI_SRC` and `PUBLIC_UMAMI_WEBSITE_ID` are set:

```bash
PUBLIC_UMAMI_SRC="https://your-umami-host/script.js"              # the full tracker URL, not the dashboard root
PUBLIC_UMAMI_WEBSITE_ID="<your-website-id>"
PUBLIC_UMAMI_RECORDER_SRC="https://your-umami-host/recorder.js"   # optional: session recordings and heatmaps
```

These are read when the server starts, so a change needs a restart and no rebuild.

### Turning it off

- **For the instance:** `PUBLIC_ANALYTICS_ENABLED=false`. No script loads, no listener runs and nothing is sent, whatever the other variables say.
- **For one browser:** **Settings → Preferences → Privacy**, or the switch at the bottom of `/privacy` when signed out. This is Umami's own `umami.disabled` key in `localStorage`.

Server telemetry (OpenTelemetry) is separate and has its own variables, see `docs/SELF_HOSTING.md`.

### What is recorded

| What                                                                 | Where in Umami                | Defined in                                           |
| -------------------------------------------------------------------- | ----------------------------- | ---------------------------------------------------- |
| Pages, by route and view: `/settings/people`, `/library/album`       | Pages                         | `src/lib/analytics/page-path.ts`                     |
| Every button, link, switch and menu item: `MiniPlayer: Next track`   | Events                        | named by the build, `scripts/usage/control-names.ts` |
| What people get done: `playlist-create`, or `playlist-create-failed` | Events                        | `src/lib/analytics/api-actions.ts`                   |
| Searches, share pages, crashed pages                                 | Events                        | `src/lib/analytics/events.ts`                        |
| Load times, and uncaught errors on Umami 3.5 or later                | Performance, Errors           | the tracker                                          |
| Role (`admin`, `member`, `demo`, `visitor`)                          | Sessions, Properties          | `src/lib/components/Analytics.svelte`                |
| Browser, installed app, `ios-app` or `android-app`                   | the Tag filter, on any report | `src/lib/components/Analytics.svelte`                |

Ids, tokens, searches, page titles and account details are never sent. The one place that names music is a public share page: `share-open` and `share-play` carry the `title` and `artist` of what was shared. Session recordings show the screen, so they do show music. They hide typed text, chats, messages that pop up, and the account and people pages, and do not run on pages with a secret in the address.

A new button is counted without any work. A new API call that changes something needs a line in `api-actions.ts`; a test fails until it has one.

### What is used, and what is not

```bash
UMAMI_URL=https://your-umami-host UMAMI_WEBSITE_ID=... UMAMI_USERNAME=... UMAMI_PASSWORD=... \
  bun run usage --days 90
```

It ranks pages, buttons and actions by use, then lists the ones that exist in this code and were never used. `--json` prints the same as data. Run it on the version that is deployed: a button whose text changed counts as a new one.

The in-app **Share links** page (Manage → Share links) keeps its own counts, which leave the owner, bots and quick reloads out. Umami counts everyone.

## Local frontend-only run (optional)

If you run the frontend without AppHost:

```bash
bun install
bun run dev
```

Make sure the API is reachable at `MUSICHOARDER_API_URL` or at the localhost fallback above.

## Scripts

- `bun run dev` — Vite dev server
- `bun run build` — production build (adapter-node → `build/index.js`)
- `bun run start:prod` — serve the production build with Bun
- `bun run check` — svelte-check + TypeScript
- `bun run lint` — oxlint (`.oxlintrc.json`, written by `bun oxlint/generate-config.mjs`), plus the markup half of `local/sideways-scroller`
- `bun run format` — oxfmt (Prettier-compatible, with Svelte and Tailwind class sorting)
- `bun run release:dry` — dry-run semantic-release

## Spotify OAuth (non-Aspire)

Spotify's redirect URI must point at the **API** (e.g. `http://localhost:5107/api/spotify/callback`). For the API to send users back to this app after login, configure **`Frontend:PublicBaseUrl`** on the API (env var `Frontend__PublicBaseUrl`) to this app's public origin, e.g. `http://localhost:3000`. `appsettings.Development.json` in the API project includes a localhost default for that.

## Migration note (Next.js → SvelteKit)

This app was ported from Next.js 16 + React 19 to SvelteKit 2 + Svelte 5 (runes) + Bun. The (app) route group is rendered client-only (`ssr = false`) because the audio player and demo-mode logic read browser-only state. The landing route (`/`) keeps SSR. The port is complete: all (app) pages (overview SSE+triggers, file browser, review queue, settings, spotify, artist detail) are fully implemented alongside the shared shell, sidebar, header, mini-player, theme toggle, demo banner, analytics, API proxy, health endpoint, player store, and `api-client.ts`. The shell has since been redesigned around the installed iPhone app — a floating tab bar with per-tab stacks, a nav bar per page, Appearance in the account menu rather than a theme toggle.
