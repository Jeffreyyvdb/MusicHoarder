# Multi-stage build for SvelteKit + Bun + adapter-node.
# Build stages use Bun for fast installs; the runtime stage uses Bun to serve
# the adapter-node output via `bun server/index.ts`.
#
# The stages are cut by what invalidates them. Both installs read only package.json and bun.lock,
# so a source change runs `bun run build` and replaces the small build layer, and nothing else:
# the runtime's node_modules layer changes only when a dependency does.

FROM oven/bun:1-alpine@sha256:7e147893b5d516a55e86dddb9e2613c9ff255533f43d88ae870f5fc86e897645 AS deps
WORKDIR /app
COPY package.json bun.lock ./
# sharing=locked: the two installs share one download cache and may start together.
RUN --mount=type=cache,id=bun,target=/root/.bun/install/cache,sharing=locked \
    bun install --frozen-lockfile

# Runtime dependencies only, in a stage of their own: pruning the build stage's node_modules
# instead would run again after every source change.
FROM oven/bun:1-alpine@sha256:7e147893b5d516a55e86dddb9e2613c9ff255533f43d88ae870f5fc86e897645 AS prod-deps
WORKDIR /app
COPY package.json bun.lock ./
RUN --mount=type=cache,id=bun,target=/root/.bun/install/cache,sharing=locked \
    bun install --frozen-lockfile --production

FROM deps AS build
COPY . .

ARG PUBLIC_SITE_URL
ENV PUBLIC_SITE_URL=$PUBLIC_SITE_URL

# Umami analytics (PUBLIC_UMAMI_*) is read at runtime via $env/dynamic/public —
# supplied by the container env (docker-compose / AppHost), not baked in here.

ENV NODE_ENV=production
RUN bun run build

# ─────────────────────────────────────────────────────────
FROM oven/bun:1-alpine@sha256:7e147893b5d516a55e86dddb9e2613c9ff255533f43d88ae870f5fc86e897645 AS runtime
WORKDIR /app
ENV NODE_ENV=production
ENV PORT=3000
ENV HOST=0.0.0.0
# The /api/mh proxy holds one fetch open per audio stream, for as long as the listener takes to read
# it. Bun's default of 256 at once is process-wide: past it every API call waits, then times out.
ENV BUN_CONFIG_MAX_HTTP_REQUESTS=2048
# adapter-node refuses bodies over 512K by default. An uploaded song may be 300 MB
# (MusicEnricher:MaxBrowserUploadBytes); the /api/mh proxy holds every other route to 11 MB.
ENV BODY_SIZE_LIMIT=301M

RUN apk add --no-cache curl \
    && addgroup --system --gid 1001 svelte \
    && adduser --system --uid 1001 svelte \
    && install -d -o 1001 -g 1001 /data/kept-builds

# Ordered from what changes least to what changes with every commit. --link makes each layer
# independent of the ones under it, so it is reused when they change; it cannot look a user name
# up in the image, hence the numeric ids (svelte:svelte, created above).
COPY --link --from=prod-deps --chown=1001:1001 /app/node_modules /app/node_modules
COPY --link --chown=1001:1001 package.json /app/package.json
COPY --link --chown=1001:1001 server /app/server
COPY --link --from=build --chown=1001:1001 /app/build /app/build

USER svelte

EXPOSE 3000

# Dokploy reads this to gate zero-downtime traffic switching
# (https://docs.dokploy.com/docs/core/applications/zero-downtime).
# Probe $PORT (not a hardcoded port) so it follows the runtime port — Aspire's compose runs the
# server on PORT=8001, not the image default 3000.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS "http://localhost:${PORT:-3000}/api/health" || exit 1

CMD ["bun", "server/index.ts"]
