using Aspire.Hosting.Docker.Resources;
using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm;

/// <summary>
/// Which deploy target a published compose file is shaped for. The app + env contract is shared
/// across all targets (that is the whole point of generating them from one AppHost); only the
/// orchestrator-specific shape — networking, rollout, image refs, ports, volumes — differs.
/// Selected at publish time via the <c>DEPLOY_TARGET</c> config value (see AppHost.cs).
/// </summary>
internal enum DeployTarget
{
    /// <summary>musichoarder.app — deployed as a Docker Stack (Swarm) under Dokploy. The default.</summary>
    Swarm,

    /// <summary>Per-PR preview stack — plain <c>docker compose up</c> via scripts/dokploy-preview.sh.</summary>
    Compose,

    /// <summary>Published self-host template — plain <c>docker compose up</c>, GHCR-pulled images.</summary>
    SelfHost,
}

/// <summary>
/// Post-processing applied to the Aspire-generated Docker Compose file
/// (<c>aspire publish</c> → <c>aspire-output/docker-compose.yaml</c>) that Dokploy deploys.
/// Kept out of <c>AppHost.cs</c> so the composition root stays focused on resource wiring.
/// </summary>
internal static class ComposeFileExtensions
{
    /// <summary>
    /// Applies every MusicHoarder-specific tweak the published compose needs, shaped for the requested
    /// <paramref name="target"/>. The app/env contract is shared; the dispatch below picks the
    /// orchestrator-specific shape so all deploy targets stay generated from this one AppHost.
    /// </summary>
    public static void ConfigureMusicHoarderDeployment(this ComposeFile file, DeployTarget target)
    {
        switch (target)
        {
            case DeployTarget.Swarm:
                file.ConfigureForSwarm();
                break;
            case DeployTarget.Compose:
                file.ConfigureForPreview();
                break;
            case DeployTarget.SelfHost:
                file.ConfigureForSelfHost();
                break;
            default:
                throw new NotSupportedException($"Deploy target '{target}' is not implemented.");
        }
    }

    /// <summary>
    /// musichoarder.app shape: deployed as a Docker Stack (Swarm) under Dokploy — overlay networks,
    /// swarm <c>deploy:</c>/<c>update_config</c> rollout, no <c>pull_policy</c>/top-level <c>restart</c>,
    /// host-bind music library + demo media. This is the body that shipped before the target seam, kept
    /// verbatim so the generated prod compose is byte-for-byte unchanged.
    /// </summary>
    private static void ConfigureForSwarm(this ComposeFile file)
    {
        var api = file.Services["api"];
        var frontend = file.Services["frontend"];

        // Do NOT set pull_policy: `docker stack deploy` rejects it ("Additional property pull_policy
        // is not allowed"). Swarm pulls on image-reference change, so re-pulling a mutable :latest
        // tag relies on the deploy running with `--resolve-image always` (or, more robustly, pinning
        // API_IMAGE/FRONTEND_IMAGE to immutable :X.Y.Z tags). Keep it unset so the file stays valid
        // for both `docker stack deploy` and plain `docker compose up`.
        api.PullPolicy = null;
        frontend.PullPolicy = null;

        // Nothing in this stack may publish a host port. Aspire emits target-only `ports:` entries
        // (`- "8001"`), and swarm turns each of those into an auto-assigned ingress port in the
        // 30000+ range on EVERY host interface. Docker-published ports bypass ufw and sit outside
        // Cloudflare, so the services were reachable straight from the internet on <host-ip>:3000x.
        // Traefik reaches them over the overlay network (Dokploy's injected labels carry the
        // container port), so `expose:` is all routing needs.
        foreach (var service in file.Services.Values)
        {
            service.WithoutPublishedPorts();
        }

        // Swarm services can only attach to swarm-scoped networks. Aspire emits the inter-service
        // `aspire` network as a plain bridge, which `docker stack deploy` rejects ("The network ...
        // cannot be used with services. Only networks scoped to the swarm can be used, such as those
        // created with the overlay driver."). Promote every network to an attachable overlay. Dokploy
        // separately attaches the public service to its own `dokploy-network` and injects the Traefik
        // labels when a Domain is configured, so inter-service traffic just needs this overlay.
        foreach (var network in file.Networks.Values)
        {
            network.Driver = "overlay";
            network.Attachable = true;
        }

        file.ExportTelemetryToHostCollector(api, frontend);

        file.PersistDataProtectionKeys(api);
        file.PersistPlaylistCovers(api);
        file.PersistCoverThumbnails(api);
        MountMusicLibrary(api);
        MountDemoMedia(api);
        file.ConfigureWishlistDownloads(api);
        file.MountSyncedSource(api);

        // ── Zero-downtime deploys ──────────────────────────────────────────────────────────────
        // Dokploy "Compose" deploys (`docker compose up`) stop the old container before the new one
        // is ready → a 502 window every release. Running the stack as a Docker Stack (swarm) instead
        // lets `update_config` gate the swap on a healthcheck. The Aspire-published images carry no
        // Docker HEALTHCHECK (those in the root Dockerfile / frontend/Dockerfile are only used by the
        // build-from-source compose), so the probes are defined here — without one swarm treats
        // "process started" as "healthy" and swaps too early. These blocks are inert under plain
        // `docker compose up`. (The api listens on ${API_PORT} (HTTP_PORTS), so probe that.)
        //
        // Both services use start-first (zero-downtime: the new task must pass its healthcheck before
        // the old one is removed), and route through the swarm VIP (see WithRollingUpdate). The
        // frontend is a stateless SSR/proxy, so overlap is free.
        //
        // The api hosts the singleton pipeline (Scanner / Fingerprint / Enrichment / LibraryBuilder),
        // which is NOT designed to run as two concurrent processes — workers don't claim DB rows
        // atomically, the one-job-at-a-time JobManager is in-memory (per-process), the
        // LibraryBuilder's destination locks are in-process, and a new instance's startup EF migration
        // can disrupt a still-running old one. start-first briefly overlaps two api tasks during a
        // deploy, so that's a known, accepted risk for this low-frequency single-user deploy (deploys
        // usually land while the pipeline is idle). Mitigations: keep api replicas at 1 (so two cold
        // starts never race), and keep migrations backward-compatible. Switch the api to
        // WithStopFirstUpdate() if you ever want to eliminate the overlap entirely.
        api.WithHttpHealthcheck("${API_PORT}", "/alive", startPeriod: "40s").WithRollingUpdate();

        // Cap the api's memory. Without a limit the .NET GC sizes itself against the whole host, so
        // a burst (the startup catch-up of a large library) can take GBs from everything else on the
        // box. With a limit the runtime keeps its heap to 75% of it and collects harder instead.
        // 3g leaves ample headroom over the ~1 GB steady state; raise API_MEMORY_LIMIT for very
        // large libraries.
        api.Deploy!.Resources = new() { Limits = new() { Memory = "${API_MEMORY_LIMIT:-3g}" } };
        frontend.WithHttpHealthcheck("8001", "/api/health", startPeriod: "20s").WithRollingUpdate();
        FinishStreamsBeforeStopping(frontend);
        file.KeepEarlierBuilds(frontend);

        // Postgres has a single data volume, so it must never run two tasks at once — stop-first
        // releases the volume before any replacement claims it. (Usually a no-op on app-only deploys:
        // swarm leaves postgres untouched when its image tag doesn't change.)
        file.Services["postgres"].WithStopFirstUpdate();

        // ── Streaming-FLAC acquisition sidecar (spotiflac) ─────────────────────────────────────
        // Ships in the stack so the hosted instance can download AND quality-upgrade with it. Two
        // swarm-shape differences from the self-host copy:
        //  - No `profiles:` gate. `docker stack deploy` does not honour compose profiles, so the task
        //    always runs; the FEATURE is gated purely by deploy env — the provider reports NotFound
        //    while SPOTIFLAC_SIDECAR_URL is empty, and it is only ever called when "spotiflac" is in
        //    MusicEnricher:DownloadProviders. An unwired sidecar therefore sits idle.
        //  - No `restart`/`pull_policy` (both rejected by stack deploy) — restart_policy comes from
        //    the deploy block below, and swarm only pulls on an image-reference change, so refreshing
        //    the mutable :latest tag relies on the same `--resolve-image always` the app images do
        //    (see README "Zero-downtime deploys"). Pin SPOTIFLAC_VERSION to freeze it instead.
        // stop-first: one task at a time. Two relays would race nothing (each acquire writes its own
        // GUID-stemmed file), but a single instance keeps upstream request volume predictable, and a
        // brief gap on redeploy only costs the in-flight track, which the chain retries.
        var sidecar = file.AddStreamingFlacSidecar().WithStopFirstUpdate();

        file.BindStorageHostPaths(api, sidecar);

        ApplyProviderEnvDefaults(api);

        // Aspire emits `depends_on` in the long (map+condition) form, which `docker stack deploy`
        // rejects ("depends_on must be a list"). Swarm ignores depends_on conditions regardless, and
        // startup ordering is already tolerated at runtime (the API retries Postgres via Npgsql; the
        // frontend's /api/health probe is independent of the API), so drop it for the published
        // compose. (The build-from-source root docker-compose.yml keeps its own healthy-gated
        // depends_on — this only affects the Aspire/Dokploy stack.)
        api.DependsOn.Clear();
        frontend.DependsOn.Clear();
    }

    /// <summary>
    /// The musichoarder.app host runs an OpenTelemetry Collector beside the stack (storing into Loki,
    /// Tempo and Prometheus), so prod exports to it while OTEL_EXPORTER_OTLP_ENDPOINT is unset. Another
    /// endpoint replaces it, and an empty one turns export off.
    /// The collector's stack owns the external <c>observability</c> overlay network, so it must be
    /// deployed first: <c>docker stack deploy</c> refuses a stack whose external network does not exist.
    /// </summary>
    private static void ExportTelemetryToHostCollector(this ComposeFile file, Service api, Service frontend)
    {
        const string network = "observability";
        file.Networks[network] = new Network { Name = network, External = true };
        api.Networks.Add(network);
        frontend.Networks.Add(network);

        ConfigureTelemetryExport(api, frontend, defaultEndpoint: "http://otel-collector:4317");
    }

    /// <summary>
    /// Telemetry is opt-in and not tied to a backend: the api and the frontend export OTLP only when
    /// OTEL_EXPORTER_OTLP_ENDPOINT is set, and then to any OTLP receiver. The standard protocol and
    /// headers variables pass through for receivers that take only HTTP or need an auth header.
    /// </summary>
    private static void ConfigureTelemetryExport(Service api, Service frontend, string defaultEndpoint = "")
    {
        // `-`, not `:-`: an endpoint set to empty must stay empty (off), not fall back to the default.
        var endpoint = $"${{OTEL_EXPORTER_OTLP_ENDPOINT-{defaultEndpoint}}}";

        api.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        api.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "${OTEL_EXPORTER_OTLP_PROTOCOL:-grpc}";
        api.Environment["OTEL_EXPORTER_OTLP_HEADERS"] = "${OTEL_EXPORTER_OTLP_HEADERS:-}";
        api.Environment["OTEL_SERVICE_NAME"] = "api";

        frontend.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        frontend.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "${OTEL_EXPORTER_OTLP_PROTOCOL:-grpc}";
        frontend.Environment["OTEL_EXPORTER_OTLP_HEADERS"] = "${OTEL_EXPORTER_OTLP_HEADERS:-}";
        frontend.Environment["OTEL_SERVICE_NAME"] = "frontend";
    }

    /// <summary>
    /// Per-PR preview shape: plain <c>docker compose up</c> via scripts/dokploy-preview.sh. Shares the
    /// swarm build's app/env contract but keeps an orchestrator-appropriate plain-compose shape —
    /// <c>restart</c>/<c>pull_policy: always</c> instead of swarm <c>deploy:</c> blocks, the destination
    /// as a managed named volume (reaped on teardown) instead of a host bind, no demo media, and the
    /// preview-only knobs (manual pipeline, no auto wishlist sync). The passkey RP id is left to derive
    /// from each preview's own host, so a preview can never act on another deployment's passkeys.
    /// </summary>
    private static void ConfigureForPreview(this ComposeFile file)
    {
        var api = file.Services["api"];
        var frontend = file.Services["frontend"];
        var postgres = file.Services["postgres"];

        // Shared app + env contract — same helpers the swarm build uses, so a new provider/feature env
        // lands on the preview automatically (no parallel file to forget).
        file.PersistDataProtectionKeys(api);
        file.PersistPlaylistCovers(api);
        file.ConfigureWishlistDownloads(api);
        ApplyProviderEnvDefaults(api);
        ConfigureTelemetryExport(api, frontend);

        // Music library: read-only source bind at the deploy-provided path; destination is a managed
        // named volume so Dokploy's compose.delete(deleteVolumes:true) reaps the per-PR build on teardown.
        api.AddVolume(new Volume { Name = "music-source", Type = "bind", Source = "${SOURCE_DIRECTORY}", Target = "${SOURCE_DIRECTORY}", ReadOnly = true });
        api.AddVolume(new Volume { Name = "musichoarder-dest", Type = "volume", Source = "musichoarder-dest", Target = "${DESTINATION_DIRECTORY}" });
        file.Volumes["musichoarder-dest"] = new Volume { Name = "musichoarder-dest", Driver = "local" };

        // Plain-compose rollout: re-pull the rebuilt pr-<n> tag every redeploy, restart on crash. No
        // swarm deploy/update_config blocks (ignored by `docker compose up` anyway).
        api.PullPolicy = "always";
        api.Restart = "always";
        frontend.PullPolicy = "always";
        frontend.Restart = "always";
        postgres.Restart = "always";

        // Previews run on the machine that serves production. One systemd slice for all of them lets the
        // host rank and cap them together (CPUWeight, CPUQuota, MemoryHigh in its previews.slice unit);
        // where no such unit exists, systemd makes the slice with its defaults and nothing changes.
        foreach (var service in file.Services.Values)
        {
            service.CgroupParent = "previews.slice";
        }

        // Readiness probes for Dokploy (no swarm rolling-update gating). Same endpoints as the swarm build.
        api.WithHttpHealthcheck("${API_PORT}", "/alive", startPeriod: "40s");
        frontend.WithHttpHealthcheck("8001", "/api/health", startPeriod: "20s");

        // Preview-only behaviour: previews are resource-constrained, so discovery runs but the heavy
        // stages (fingerprint/enrich/build) are driven manually from the UI; no background wishlist sync.
        api.Environment["MusicEnricher__AutoStartPipeline"] = "false";
        api.Environment["Spotify__WishlistSyncIntervalMinutes"] = "0";
        // The one redirect URI registered with Spotify is the relay's; scripts/dokploy-preview.sh sets it.
        api.Environment["Spotify__OAuthRelayUrl"] = "${SPOTIFY_OAUTH_RELAY_URL}";

        // No swarm depends_on conditions (the api retries Postgres via Npgsql; the frontend's health
        // probe is independent). No demo media on previews (MountDemoMedia is swarm-only).
        api.DependsOn.Clear();
        frontend.DependsOn.Clear();

        // No published host ports here either: under plain `docker compose up` a target-only
        // `ports:` entry binds a random ephemeral port on 0.0.0.0, exposing every preview outside
        // Traefik (and outside ufw, which Docker-published ports bypass). Traefik routes to the
        // container port over the Dokploy project network.
        foreach (var service in file.Services.Values)
        {
            service.WithoutPublishedPorts();
        }

        // ── Single shared network (fixes Dokploy preview 504 Gateway Timeouts) ───────────────────
        // Aspire emits a dedicated `aspire` bridge network and pins every service to it. On Dokploy,
        // each *isolated* compose stack ALSO gets a per-app project network (named after the appName,
        // e.g. `mh-pr-278-ohgunr`) that Dokploy attaches every service AND dokploy-traefik to for
        // routing — so the containers end up dual-homed. Dokploy injects only the `traefik.http.*`
        // labels onto plain compose stacks, no `traefik.docker.network` disambiguator, so Traefik's
        // docker provider can resolve the frontend to its `aspire` IP — a network Traefik is NOT on —
        // and every request black-holes into a 504 even though the container serves 200 internally
        // (sveltejs unaffected; this is pure ingress routing). Services already reach each other by
        // name on the shared Dokploy project network, so drop the redundant `aspire` network: all
        // services then sit on that one network — the working pre-#262 / pr-199 topology.
        //
        // Preview-only: the swarm/prod build keeps the network (promoted to an overlay) because Dokploy
        // stamps `traefik.swarm.network=dokploy-network` on swarm services, which disambiguates; and
        // self-host is a standalone single-network `docker compose up` that never had the bug.
        foreach (var service in file.Services.Values)
        {
            service.Networks.Clear();
        }
        file.Networks.Clear();
    }

    /// <summary>
    /// Published self-host template: plain <c>docker compose up</c> with prebuilt GHCR images. Like the
    /// preview shape (bridge network, restart/pull_policy, no swarm/dashboard) but tuned for a standalone
    /// self-hoster — versioned GHCR image refs, the music library + built destination as host binds (real
    /// files on disk, not a managed volume), published host ports so the app is reachable without a
    /// reverse proxy, and a direct Spotify redirect (self-hosters register their own app, so there is no
    /// shared relay). End-user env var names (MUSIC_SOURCE_PATH / MUSIC_DESTINATION_PATH / PUBLIC_BASE_URL /
    /// MUSICHOARDER_VERSION) are preserved so existing .env files keep working.
    /// </summary>
    private static void ConfigureForSelfHost(this ComposeFile file)
    {
        // Fixed trial password so an empty .env boots. Alphanumeric+hyphen only: it is embedded
        // verbatim in the postgresql:// URI env vars, so it must never need URL-encoding.
        const string devPostgresPassword = "musichoarder-dev";

        var api = file.Services["api"];
        var frontend = file.Services["frontend"];
        var postgres = file.Services["postgres"];

        // Shared app + env contract — same helpers as swarm/preview, so new provider/feature env lands here too.
        file.PersistDataProtectionKeys(api);
        file.PersistPlaylistCovers(api);
        file.ConfigureWishlistDownloads(api);
        file.MountSyncedSource(api);
        ApplyProviderEnvDefaults(api);
        ConfigureTelemetryExport(api, frontend);

        // Prebuilt images pulled from GHCR, pinned by MUSICHOARDER_VERSION (defaults to :latest). The
        // build-from-source override (docker-compose.build.yml) layers `build:` on these same services.
        api.Image = "ghcr.io/jeffreyyvdb/musichoarder/api:${MUSICHOARDER_VERSION:-latest}";
        frontend.Image = "ghcr.io/jeffreyyvdb/musichoarder/frontend:${MUSICHOARDER_VERSION:-latest}";

        // Keep the Postgres data volume name the hand-written template used. Aspire names it
        // "musichoarder-volume"; switching the published file to that would mount a fresh volume and
        // orphan an existing self-hoster's database on upgrade. Rename it back to "postgres-data".
        foreach (var v in postgres.Volumes)
        {
            if (v.Source == "musichoarder-volume") { v.Source = "postgres-data"; v.Name = "postgres-data"; }
        }
        file.Volumes.Remove("musichoarder-volume");
        file.Volumes["postgres-data"] = new Volume { Name = "postgres-data", Driver = "local" };

        // Host music library on disk: read-only source + writable destination, both host binds at the
        // app's fixed container paths. Keeps the familiar MUSIC_SOURCE_PATH / MUSIC_DESTINATION_PATH env.
        api.Environment["MusicEnricher__SourceDirectory"] = "/music/source";
        api.Environment["MusicEnricher__DestinationDirectory"] = "/music/destination";
        // Relative defaults (resolved against the compose file's directory) so a trial boots with no
        // .env: Compose auto-creates the dirs if missing. Real installs point these at library paths.
        api.AddVolume(new Volume { Name = "music-source", Type = "bind", Source = "${MUSIC_SOURCE_PATH:-./music-source}", Target = "/music/source", ReadOnly = true });
        api.AddVolume(new Volume { Name = "music-destination", Type = "bind", Source = "${MUSIC_DESTINATION_PATH:-./music-destination}", Target = "/music/destination" });

        // Soulseek (user-operated slskd): the api needs read-write access to slskd's completed-downloads
        // directory so it can move finished files into its own staging dir. Optional — the /dev/null
        // fallback (same trick as the cookies bind) keeps the compose valid when slskd isn't used;
        // the integration stays off unless SLSKD_URL + SLSKD_API_KEY are set. Read-write on purpose.
        api.Environment["Slskd__DownloadsDirectory"] = "${SLSKD_DOWNLOADS_DIR:-/data/slskd-downloads}";
        api.AddVolume(new Volume { Name = "slskd-downloads", Type = "bind", Source = "${SLSKD_DOWNLOADS_HOST_PATH:-/dev/null}", Target = "/data/slskd-downloads" });

        // Published host ports so `docker compose up` is reachable at localhost without a reverse proxy.
        // Pin the API's container port to 8080 (self-host has no API_PORT deploy var) and point the
        // frontend straight at it; drop Aspire's service-discovery vars that reference ${API_PORT}.
        api.Ports = ["5050:8080"];
        frontend.Ports = ["3000:8001"];
        api.Environment["HTTP_PORTS"] = "8080";
        frontend.Environment["MUSICHOARDER_API_URL"] = "http://api:8080";
        frontend.Environment.Remove("API_HTTP");
        frontend.Environment.Remove("API_HTTPS");
        frontend.Environment.Remove("services__api__http__0");

        // Run the API as this user and group instead of root (docker/api-entrypoint.sh). Empty keeps
        // root, which is what existing installs' volumes need; set both to the owner of the
        // writable mounts (destination library, downloads, keys) to drop root.
        api.Environment["PUID"] = "${PUID:-}";
        api.Environment["PGID"] = "${PGID:-}";

        // No hosted demo on a self-host install — drop the demo-media dir (the seeder falls back to its
        // synthetic seed when unset).
        api.Environment.Remove("MusicEnricher__DemoMediaDirectory");

        // Plain-compose rollout.
        api.PullPolicy = "always";
        api.Restart = "always";
        frontend.PullPolicy = "always";
        frontend.Restart = "always";
        postgres.Restart = "always";

        api.WithHttpHealthcheck("8080", "/alive", startPeriod: "40s");
        frontend.WithHttpHealthcheck("8001", "/api/health", startPeriod: "20s");

        // Spotify: self-hosters register their own app and redirect the browser straight back through
        // their public origin (PUBLIC_BASE_URL) — no shared relay, so drop the relay env and the
        // frontend's relay-only vars.
        api.Environment.Remove("Spotify__OAuthRelayUrl");
        api.Environment.Remove("Spotify__OAuthStateSigningKey"); // relay-only; the API signs the state with a per-process key
        api.Environment["Spotify__OAuthRedirectBaseUrl"] = "${PUBLIC_BASE_URL:-http://localhost:3000}";
        frontend.Environment.Remove("SPOTIFY_OAUTH_STATE_SIGNING_KEY");
        frontend.Environment.Remove("SPOTIFY_RETURN_ORIGIN_ALLOWLIST");

        // End-user ergonomics: a human edits .env here (unlike the deploy-env targets, which always
        // set every var), so default everything to a working localhost trial — an EMPTY .env boots.
        // Real deployments override in .env. Why each default is safe:
        //  - POSTGRES_PASSWORD: a fixed dev value is acceptable because postgres is expose-only on
        //    the internal compose network (never published on the host).
        //  - OWNER_EMAIL: purely a sign-in identifier when no Resend key is set — the console
        //    magic-link sender writes the link to the logs; no email is ever sent to it.
        //  - PUBLIC_BASE_URL: localhost matches the published frontend port (3000).
        file.Services["postgres"].Environment["POSTGRES_PASSWORD"] = $"${{POSTGRES_PASSWORD:-{devPostgresPassword}}}";
        api.Environment["Auth__OwnerEmail"] = "${OWNER_EMAIL:-owner@musichoarder.local}";
        api.Environment["Frontend__PublicBaseUrl"] = "${PUBLIC_BASE_URL:-http://localhost:3000}";
        api.Environment["Auth__DemoUserEmail"] = "${DEMO_USER_EMAIL:-demo@musichoarder.local}";
        api.Environment["Resend__FromAddress"] = "${RESEND_FROM_ADDRESS:-noreply@musichoarder.local}";

        // Aspire generates the api connection-string env with bare ${POSTGRES_PASSWORD}; give every
        // occurrence the same default so an unset var doesn't hand postgres the default while the
        // API connects with "". Exact-token replace: the :-/:? forms don't contain the bare closed
        // token, so this can't double-apply.
        foreach (var svc in file.Services.Values)
        {
            foreach (var key in svc.Environment.Keys.ToList())
            {
                svc.Environment[key] = svc.Environment[key]
                    .Replace("${POSTGRES_PASSWORD}", $"${{POSTGRES_PASSWORD:-{devPostgresPassword}}}");
            }
        }

        // Optional streaming-FLAC acquisition sidecar (spotiflac). Profile-gated here so it is inert
        // unless the operator opts in with COMPOSE_PROFILES=spotiflac — safe to ship in the shared
        // self-host compose (a git-synced instance enables it via .env alone, no compose edit). The
        // build-from-source override layers `build:` on it.
        var spotiflac = file.AddStreamingFlacSidecar();
        spotiflac.Profiles = ["spotiflac"];
        spotiflac.Restart = "always";
        spotiflac.PullPolicy = "always";

        api.DependsOn.Clear();
        frontend.DependsOn.Clear();
    }

    /// <summary>
    /// Provider/feature env that both deploy shapes share: the QualityGrading + LyricsTranscription
    /// endpoints default to compose <c>${VAR:-default}</c> fallbacks (the deploy env may leave them
    /// unset). Encoding them here keeps every generated compose faithful so none drifts back to a bare
    /// <c>${...}</c> with no fallback — the failure that once shipped AI lyrics transcription invisible.
    /// A blank API key still leaves each feature off; only the model/endpoint defaults are filled.
    /// </summary>
    private static void ApplyProviderEnvDefaults(Service api)
    {
        api.Environment["QualityGrading__Model"] = "${QUALITY_GRADING_MODEL:-qwen/qwen4-35b-a3b}";
        api.Environment["QualityGrading__BaseUrl"] = "${QUALITY_GRADING_BASE_URL:-https://openrouter.ai/api/v1}";
        api.Environment["LyricsTranscription__BaseUrl"] = "${LYRICS_TRANSCRIPTION_BASE_URL:-https://api.groq.com/openai/v1}";
        api.Environment["LyricsTranscription__Model"] = "${LYRICS_TRANSCRIPTION_MODEL:-whisper-large-v3}";
        api.Environment["LyricsTranscription__LlmModel"] = "${LYRICS_TRANSCRIPTION_LLM_MODEL:-google/gemini-2.5-flash-lite}";
        api.Environment["LyricsTranslation__Model"] = "${LYRICS_TRANSLATION_MODEL:-google/gemini-3.8-flash}";
        // Last.fm scrobbling. Blank → off until someone fills the keys in under Settings.
        api.Environment["LastFm__ApiKey"] = "${LASTFM_API_KEY:-}";
        api.Environment["LastFm__ApiSecret"] = "${LASTFM_API_SECRET:-}";
        // Notifications for the iPhone app (APNs). All blank → the app gets none, which is every
        // instance whose operator does not build the app themselves; the bundle id alone has a default.
        api.Environment["Apns__TeamId"] = "${APNS_TEAM_ID:-}";
        api.Environment["Apns__KeyId"] = "${APNS_KEY_ID:-}";
        api.Environment["Apns__BundleId"] = "${APNS_BUNDLE_ID:-com.musichoarder.app}";
        api.Environment["Apns__PrivateKey"] = "${APNS_PRIVATE_KEY:-}";
        // Soulseek via user-operated slskd. All blank → integration off; the "slskd" chain entry then
        // reports NotFound and every wishlist download falls through to yt-dlp, so these defaults are
        // safe on instances (e.g. the public VPS) that never configure slskd.
        api.Environment["Slskd__BaseUrl"] = "${SLSKD_URL:-}";
        api.Environment["Slskd__ApiKey"] = "${SLSKD_API_KEY:-}";
        api.Environment["Slskd__DownloadsDirectory"] = "${SLSKD_DOWNLOADS_DIR:-}";
        // Optional streaming-FLAC acquisition sidecar (spotiflac). Blank → the "spotiflac" chain entry
        // reports NotFound and downloads fall through, so this default is safe on instances that never
        // run the (separate, off-by-default) sidecar. Operators opt in by setting the URL alone — the
        // chain already leads with "spotiflac".
        api.Environment["StreamingFlac__SidecarUrl"] = "${SPOTIFLAC_SIDECAR_URL:-}";
        // Quality-first default order: lossless sidecar → Soulseek → yt-dlp (lossy Opus, the floor).
        // Each unconfigured link reports NotFound and falls through, so the default is inert on an
        // instance that runs neither sidecar. The trailing blank slot stays free for a fourth entry.
        api.Environment["MusicEnricher__DownloadProviders__0"] = "${DOWNLOAD_PROVIDER_1:-spotiflac}";
        api.Environment["MusicEnricher__DownloadProviders__1"] = "${DOWNLOAD_PROVIDER_2:-slskd}";
        api.Environment["MusicEnricher__DownloadProviders__2"] = "${DOWNLOAD_PROVIDER_3:-yt-dlp}";
        api.Environment["MusicEnricher__DownloadProviders__3"] = "${DOWNLOAD_PROVIDER_4:-}";
        // Instance sync: role is pure config on one shared build — Push on the private instance,
        // Receive on the public one, Off (the default) everywhere else. The key gates the
        // internet-facing receive endpoints, so generate a long random one (openssl rand -base64 48).
        api.Environment["Sync__Mode"] = "${SYNC_MODE:-Off}";
        api.Environment["Sync__ApiKey"] = "${SYNC_API_KEY:-}";
        api.Environment["Sync__RemoteBaseUrl"] = "${SYNC_REMOTE_URL:-}";
        api.Environment["Sync__SyncedSourceDirectory"] = "${SYNC_SOURCE_DIR:-/data/synced-source}";
        // Two-way like/favorite sync with Navidrome (Subsonic). Inert unless all three creds are set;
        // point BaseUrl at the Navidrome origin reachable from the API container.
        api.Environment["Navidrome__BaseUrl"] = "${NAVIDROME_URL:-}";
        api.Environment["Navidrome__Username"] = "${NAVIDROME_USERNAME:-}";
        api.Environment["Navidrome__Password"] = "${NAVIDROME_PASSWORD:-}";
        // Build uncertain (NeedsReview) tracks into the library instead of holding them out until a human
        // approves. Default off (strict-Matched builds only); set ENABLE_BUILD_NEEDS_REVIEW=true to opt in.
        // Built provisional tracks are flagged GROUPING="Needs Review" in-file and get a "REVIEW" badge.
        api.Environment["MusicEnricher__EnableBuildNeedsReview"] = "${ENABLE_BUILD_NEEDS_REVIEW:-false}";
        // Periodic re-scan of the source library, so files copied onto the share are ingested without a
        // manual Scan (otherwise a scan only fires on startup, on a source reconnect, or after a
        // download). 0 disables. SCAN_SETTLE_SECONDS is how long a file must sit untouched before it's
        // indexed — the guard that stops a scan landing mid-copy from indexing a truncated file.
        api.Environment["MusicEnricher__AutoScanIntervalMinutes"] = "${AUTO_SCAN_INTERVAL_MINUTES:-15}";
        api.Environment["MusicEnricher__ScanSettleSeconds"] = "${SCAN_SETTLE_SECONDS:-60}";
        // Disk for songs decoded for players that cannot play the file as it is. It is /data/stream-cache in
        // the container layer: on the host's disk, and gone with the container, so it needs no volume.
        api.Environment["MusicEnricher__StreamDecodeCacheMaxMegabytes"] = "${STREAM_CACHE_MAX_MB:-8192}";
    }

    /// <summary>
    /// Named volume backing the sync-receive managed directory. Harmless (empty) when the instance
    /// isn't a receiver; required so received files survive redeploys when it is.
    /// </summary>
    private static void MountSyncedSource(this ComposeFile file, Service api)
    {
        api.AddVolume(new Volume { Name = "musichoarder-synced-source", Type = "volume", Source = "musichoarder-synced-source", Target = "/data/synced-source" });
        file.Volumes["musichoarder-synced-source"] = new Volume { Name = "musichoarder-synced-source", Driver = "local" };
    }

    /// <summary>
    /// Swarm rolling update for a stateless request-path service: <c>start-first</c> keeps the old
    /// task serving until the new one passes its healthcheck (zero-downtime), rolling back if it
    /// never goes healthy.
    /// <para>
    /// start-first alone still drops requests: Traefik's swarm provider (Dokploy's Traefik uses it)
    /// routes to task IPs it re-reads only every 15s, so after the old task stops it keeps sending
    /// requests to a dead IP until the next poll (502s and hung requests). <c>traefik.swarm.lbswarm</c>
    /// routes to the service's virtual IP instead: swarm adds the new task to it once its healthcheck
    /// passes and takes the old one out before stopping it.
    /// </para>
    /// </summary>
    public static Service WithRollingUpdate(this Service service)
    {
        service.Deploy = SwarmUpdate("start-first");
        (service.Deploy.Labels ??= new())["traefik.swarm.lbswarm"] = "true";
        return service;
    }

    /// <summary>
    /// Turns every published <c>ports:</c> entry into an internal-only <c>expose:</c> entry, so the
    /// service stays reachable from other containers on its networks (Traefik included) but binds
    /// nothing on the host. Handles both the target-only form (<c>"8001"</c>) and <c>"host:target"</c>.
    /// </summary>
    public static Service WithoutPublishedPorts(this Service service)
    {
        foreach (var port in service.Ports)
        {
            var target = TargetPort(port);
            if (!service.Expose.Contains(target))
            {
                service.Expose.Add(target);
            }
        }

        service.Ports.Clear();
        return service;
    }

    /// <summary>
    /// The container side of a compose port mapping: everything after the last <c>:</c> that is not
    /// inside a <c>${...}</c> placeholder (so <c>"${API_PORT:-8080}"</c> stays whole).
    /// </summary>
    private static string TargetPort(string port)
    {
        var depth = 0;
        var lastSeparator = -1;
        for (var i = 0; i < port.Length; i++)
        {
            switch (port[i])
            {
                case '{': depth++; break;
                case '}': depth--; break;
                case ':' when depth == 0: lastSeparator = i; break;
            }
        }

        return port[(lastSeparator + 1)..];
    }

    /// <summary>
    /// Swarm update for a single-instance service — one that must never run two copies at once
    /// (Postgres' single data volume, or the API with its in-process singleton pipeline).
    /// <c>stop-first</c> tears down the old task before the new one starts, so they never overlap, at
    /// the cost of a brief gap on redeploy.
    /// </summary>
    public static Service WithStopFirstUpdate(this Service service)
    {
        service.Deploy = SwarmUpdate("stop-first");
        return service;
    }

    private static Deploy SwarmUpdate(string order) => new()
    {
        Mode = "replicated",
        Replicas = 1,
        UpdateConfig = new()
        {
            Order = order,
            Parallelism = 1,
            Delay = "5s",
            FailureAction = "rollback",
            Monitor = "60s",
        },
        RestartPolicy = new() { Condition = "any", Delay = "5s" },
    };

    /// <summary>
    /// Adds a <c>curl</c>-based HTTP liveness healthcheck. <paramref name="port"/> may be a literal
    /// or a compose variable reference (e.g. <c>${API_PORT}</c>); <c>curl</c> is present in both
    /// runtime images.
    /// </summary>
    public static Service WithHttpHealthcheck(this Service service, string port, string path, string startPeriod)
    {
        service.Healthcheck = new Healthcheck
        {
            Test = new() { "CMD-SHELL", $"curl -fsS http://localhost:{port}{path} || exit 1" },
            Interval = "10s",
            Timeout = "5s",
            Retries = 6,
            StartPeriod = startPeriod,
        };
        return service;
    }

    /// <summary>
    /// Persists ASP.NET DataProtection keys in a named volume so auth sessions survive a redeploy
    /// (otherwise every deploy invalidates existing session cookies).
    /// </summary>
    private static void PersistDataProtectionKeys(this ComposeFile file, Service api)
    {
        api.AddVolume(new Volume { Name = "musichoarder-dpkeys", Type = "volume", Source = "musichoarder-dpkeys", Target = "/data/dpkeys" });
        file.Volumes["musichoarder-dpkeys"] = new Volume { Name = "musichoarder-dpkeys", Driver = "local" };
    }

    /// <summary>
    /// Keeps the playlist covers people upload (<c>/data/playlist-covers</c>) across redeploys: unlike the
    /// thumbnails, nothing can make them again.
    /// </summary>
    private static void PersistPlaylistCovers(this ComposeFile file, Service api)
    {
        api.AddVolume(new Volume { Name = "musichoarder-playlist-covers", Type = "volume", Source = "musichoarder-playlist-covers", Target = "/data/playlist-covers" });
        file.Volumes["musichoarder-playlist-covers"] = new Volume { Name = "musichoarder-playlist-covers", Driver = "local" };
    }

    /// <summary>
    /// Keeps the resized cover thumbnails (<c>/data/cover-thumbs</c>) across redeploys. In the container
    /// layer every deploy threw them away, and the next album grid regenerated each one from a cold read
    /// of the library's network mount, which serialises parallel opens: bursts of covers took 1-1.5 s.
    /// Swarm only: the self-host shape may run as <c>PUID</c>, and a new named volume is owned by root.
    /// </summary>
    private static void PersistCoverThumbnails(this ComposeFile file, Service api)
    {
        api.AddVolume(new Volume { Name = "musichoarder-cover-thumbs", Type = "volume", Source = "musichoarder-cover-thumbs", Target = "/data/cover-thumbs" });
        file.Volumes["musichoarder-cover-thumbs"] = new Volume { Name = "musichoarder-cover-thumbs", Driver = "local" };
    }

    /// <summary>
    /// Lets a replaced frontend finish the songs it is sending. Every stream passes through it, and swarm
    /// kills a stopping task after 10s, which cut whatever was playing on every deploy. New requests
    /// already go to the new task, and the old one exits as soon as its last stream ends, so the ten
    /// minutes are only a limit. SHUTDOWN_TIMEOUT is adapter-node's own limit in seconds, a little shorter
    /// so that it closes what is left itself.
    /// <para>
    /// Not the api: its background pipeline keeps running while it drains, and two of those must not
    /// overlap for minutes. The frontend's proxy picks a stream up again from the new api instead
    /// (frontend/src/lib/server/resumable-body.ts).
    /// </para>
    /// </summary>
    private static void FinishStreamsBeforeStopping(Service frontend)
    {
        frontend.StopGracePeriod = "10m";
        frontend.Environment["SHUTDOWN_TIMEOUT"] = "590";
    }

    /// <summary>
    /// Shares the JavaScript of earlier builds between frontend containers, so an app that was open
    /// before a deploy can still load its views (frontend/server/kept-builds.ts). The image creates the
    /// directory for its own user, which is where a new named volume takes its owner from.
    /// </summary>
    private static void KeepEarlierBuilds(this ComposeFile file, Service frontend)
    {
        frontend.Environment["KEPT_BUILDS_DIR"] = "/data/kept-builds";
        frontend.AddVolume(new Volume { Name = "musichoarder-kept-builds", Type = "volume", Source = "musichoarder-kept-builds", Target = "/data/kept-builds" });
        file.Volumes["musichoarder-kept-builds"] = new Volume { Name = "musichoarder-kept-builds", Driver = "local" };
    }

    /// <summary>
    /// On musichoarder.app, downloads, synced-source and the destination library live on an rclone FUSE
    /// mount. Host bind mounts of its subdirectories (fstab binds onto a named volume's <c>_data</c>,
    /// local-driver bind opts) go stale once rclone reissues a directory node: runc then fails every new
    /// container with ENOENT on them, so deploys roll back and a crashed api cannot restart, while a bind
    /// straight from the FUSE path keeps working. So the stack binds the host paths themselves, resolved
    /// fresh at each container start. The content store is a subdirectory of the downloads path there, so
    /// its nested mount is dropped. A deploy without these variables fails instead of starting on empty
    /// directories.
    /// </summary>
    private static void BindStorageHostPaths(this ComposeFile file, Service api, Service sidecar)
    {
        BindHostPath(api, "/data/downloads", "DOWNLOADS_HOST_PATH");
        BindHostPath(sidecar, "/data/downloads", "DOWNLOADS_HOST_PATH");
        BindHostPath(api, "/data/synced-source", "SYNCED_SOURCE_HOST_PATH");
        BindHostPath(api, "${DESTINATION_DIRECTORY}", "DESTINATION_HOST_PATH");

        api.Volumes.Remove(api.Volumes.Single(v => v.Target == "/data/downloads/content"));
        file.Volumes.Remove("musichoarder-downloads");
        file.Volumes.Remove("musichoarder-content");
        file.Volumes.Remove("musichoarder-synced-source");
    }

    private static void BindHostPath(Service service, string target, string hostPathVariable)
    {
        var mount = service.Volumes.Single(v => v.Target == target);
        mount.Type = "bind";
        mount.Source = $"${{{hostPathVariable}:?{hostPathVariable} must name the host directory to bind}}";
    }

    /// <summary>
    /// Bind-mounts the host music library into the API container at the same paths the app reads
    /// (compose interpolates <c>${SOURCE_DIRECTORY}</c>/<c>${DESTINATION_DIRECTORY}</c> from the
    /// deploy env). <see cref="BindStorageHostPaths"/> later points the destination's host side elsewhere.
    /// </summary>
    private static void MountMusicLibrary(Service api)
    {
        api.AddVolume(new Volume { Name = "music-source", Type = "bind", Source = "${SOURCE_DIRECTORY}", Target = "${SOURCE_DIRECTORY}", ReadOnly = true });
        api.AddVolume(new Volume { Name = "music-destination", Type = "bind", Source = "${DESTINATION_DIRECTORY}", Target = "${DESTINATION_DIRECTORY}" });
    }

    /// <summary>
    /// Read-only bind mount that supplies the <em>hosted demo</em> with real, playable songs. Only the
    /// hosted deploy populates <c>${DEMO_MEDIA_DIRECTORY}</c> (the owner rsyncs a few curated albums
    /// there); the env var and mount default to <c>/srv/demo-media</c>, so an empty/absent directory
    /// makes the seeder fall back to the synthetic demo seed (see <c>DemoSeederHostedService</c>). No
    /// copyrighted audio enters the repo — the files live only on the demo host. Self-hosters use the
    /// separate committed <c>docker-compose.yml</c>, which has no demo mount at all.
    /// </summary>
    private static void MountDemoMedia(Service api)
    {
        api.AddVolume(new Volume { Name = "demo-media", Type = "bind", Source = "${DEMO_MEDIA_DIRECTORY:-/srv/demo-media}", Target = "${DEMO_MEDIA_DIRECTORY:-/srv/demo-media}", ReadOnly = true });
        api.Environment["MusicEnricher__DemoMediaDirectory"] = "${DEMO_MEDIA_DIRECTORY:-/srv/demo-media}";
    }

    /// <summary>
    /// Wires the owner-only wishlist downloader for prod. Everything defaults OFF/empty so adding this
    /// is inert until the deploy env opts in (set <c>ENABLE_WISHLIST_DOWNLOADS=true</c> in Dokploy):
    /// <list type="bullet">
    /// <item><c>DownloadDirectory</c> is a managed named volume (the source mount is read-only), indexed
    /// by the scanner as an extra source root so downloads flow through the normal pipeline.</item>
    /// <item><c>EnableWishlistDownloads</c> gates the feature + manual trigger; <c>AutoDownloadWishlist</c>
    /// additionally lets the worker auto-fetch the owner's Pending items in the background.</item>
    /// <item>An optional YouTube cookies file (Netscape format) on the host clears YouTube's
    /// datacenter-IP bot check — point <c>YTDLP_COOKIES_HOST_PATH</c> at it and set
    /// <c>YTDLP_COOKIES_PATH=/data/cookies/youtube.txt</c>. Unset → binds <c>/dev/null</c> (the API
    /// only passes <c>--cookies</c> when the file exists), so it's harmless.</item>
    /// </list>
    /// yt-dlp + ffmpeg + deno are baked into the API image (Dockerfile.api-base).
    /// </summary>
    private static void ConfigureWishlistDownloads(this ComposeFile file, Service api)
    {
        api.Environment["MusicEnricher__EnableWishlistDownloads"] = "${ENABLE_WISHLIST_DOWNLOADS:-false}";
        api.Environment["MusicEnricher__AutoDownloadWishlist"] = "${AUTO_DOWNLOAD_WISHLIST:-false}";
        api.Environment["MusicEnricher__DownloadDirectory"] = "/data/downloads";
        api.Environment["MusicEnricher__YtDlpCookiesPath"] = "${YTDLP_COOKIES_PATH:-}";
        api.Environment["MusicEnricher__YtDlpExtraArgs"] = "${YTDLP_EXTRA_ARGS:-}";

        api.AddVolume(new Volume { Name = "musichoarder-downloads", Type = "volume", Source = "musichoarder-downloads", Target = "/data/downloads" });
        file.Volumes["musichoarder-downloads"] = new Volume { Name = "musichoarder-downloads", Driver = "local" };

        // Optional cookies bind: harmless /dev/null when YTDLP_COOKIES_HOST_PATH is unset.
        api.AddVolume(new Volume { Name = "youtube-cookies", Type = "bind", Source = "${YTDLP_COOKIES_HOST_PATH:-/dev/null}", Target = "/data/cookies/youtube.txt", ReadOnly = true });

        file.ConfigureAudioStorage(api);
    }

    /// <summary>
    /// Storage mode and audio assets. <c>Folders</c> and adoption off are the defaults, so this is inert
    /// until the deploy env opts in (<c>STORAGE_MODE=Hosted</c>, <c>ENABLE_AUDIO_ASSET_ADOPTION=true</c>).
    /// The content store is its own named volume, mounted inside the downloads volume because the API
    /// requires it under <c>DownloadDirectory</c>: the scanner indexes stored files from there.
    /// </summary>
    private static void ConfigureAudioStorage(this ComposeFile file, Service api)
    {
        api.Environment["MusicEnricher__StorageMode"] = "${STORAGE_MODE:-Folders}";
        api.Environment["MusicEnricher__ContentStoreDirectory"] = "/data/downloads/content";
        api.Environment["MusicEnricher__EnableAudioAssetAdoption"] = "${ENABLE_AUDIO_ASSET_ADOPTION:-false}";
        api.Environment["MusicEnricher__AudioAssetAdoptionConcurrency"] = "${AUDIO_ASSET_ADOPTION_CONCURRENCY:-2}";

        api.AddVolume(new Volume { Name = "musichoarder-content", Type = "volume", Source = "musichoarder-content", Target = "/data/downloads/content" });
        file.Volumes["musichoarder-content"] = new Volume { Name = "musichoarder-content", Driver = "local" };
    }

    /// <summary>
    /// Adds the optional streaming-FLAC acquisition sidecar (<c>spotiflac</c>) — the container behind the
    /// <c>spotiflac</c> download/upgrade provider. Shared by every shape that ships it so the two never
    /// drift; the caller applies its own rollout style (profiles + <c>restart</c> for plain compose,
    /// swarm <c>deploy:</c> blocks for the stack).
    /// <para>
    /// It pulls its own GHCR image (versioned independently of the app's semver line) and shares the
    /// API's download staging volume at the same absolute path, so the FLAC path it returns resolves
    /// inside the API container. Nothing about it is compiled into the API — the integration stays off
    /// until <c>SPOTIFLAC_SIDECAR_URL</c> is set and <c>spotiflac</c> appears in the
    /// <c>MusicEnricher:DownloadProviders</c> chain (which drives wishlist downloads AND quality
    /// upgrades — see <c>QualityUpgradeService</c>).
    /// </para>
    /// <para>
    /// Logs are capped: a crash-looping build of this container once filled a host disk with a single
    /// unbounded JSON log, and the sidecar is the only service here whose upstream is a third party.
    /// </para>
    /// <para>
    /// Single-node assumption: the shared staging volume uses the <c>local</c> driver, so under swarm the
    /// api and sidecar tasks must land on the same node for the returned path to resolve. Add a placement
    /// constraint if the stack ever spans more than one node.
    /// </para>
    /// </summary>
    private static Service AddStreamingFlacSidecar(this ComposeFile file)
    {
        var sidecar = new Service
        {
            Name = "spotiflac",
            Image = "ghcr.io/jeffreyyvdb/musichoarder/spotiflac:${SPOTIFLAC_VERSION:-latest}",
            Networks = ["aspire"],
            Environment = new()
            {
                // Optional self-hosted backends / extension registry override instead of the defaults.
                ["SPOTIFLAC_TIDAL_CUSTOM_API"] = "${SPOTIFLAC_TIDAL_CUSTOM_API:-}",
                ["SPOTIFLAC_QOBUZ_LOCAL_API_URL"] = "${SPOTIFLAC_QOBUZ_LOCAL_API_URL:-}",
                ["SPOTIFLAC_REGISTRIES"] = "${SPOTIFLAC_REGISTRIES:-}",
            },
            Volumes =
            [
                new Volume { Name = "musichoarder-downloads", Type = "volume", Source = "musichoarder-downloads", Target = "/data/downloads" },
            ],
            Healthcheck = new Healthcheck
            {
                // Check local container liveness (/live), never third-party provider reachability (/health),
                // so an upstream Tidal/Qobuz outage cannot cause Swarm to kill-loop the task or block deploys.
                Test = ["CMD", "python", "-c", "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://localhost:8000/live').status==200 else 1)"],
                Interval = "30s",
                Timeout = "10s",
                Retries = 3,
                StartPeriod = "45s",
            },
            Logging = new Logging
            {
                Driver = "json-file",
                Options = new() { ["max-size"] = "10m", ["max-file"] = "3" },
            },
        };

        file.Services["spotiflac"] = sidecar;
        return sidecar;
    }
}
