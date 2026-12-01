using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Artwork;

public interface IArtistImageService
{
    /// <summary>
    /// The artist's portrait CDN URL, from the database cache only. Never blocks on a provider:
    /// a missing or stale row is enqueued for <see cref="ArtistImagePrefetchBackgroundService"/>
    /// and whatever is cached (possibly stale, possibly null = negative cache) is returned now.
    /// <paramref name="large"/> picks the hero-sized portrait when the provider offered one.
    /// Null when disabled, the name is blank or over-long, or no row exists yet.
    /// </summary>
    Task<string?> GetImageUrlAsync(string name, bool large = false, CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetImageUrlAsync"/>, also saying whether a background lookup is pending for the
    /// name — so a miss can be cached briefly while the portrait may still arrive, and for longer
    /// once the providers have said they have none.
    /// </summary>
    Task<ArtistImageLookup> LookupAsync(string name, bool large = false, CancellationToken ct = default);

    /// <summary>
    /// Cached rows for many display names in one indexed query — the bulk map the artists grid
    /// fetches instead of one redirect per tile. Values are null for names with no row; known
    /// names without a fresh row are enqueued for background refresh.
    /// </summary>
    Task<IReadOnlyDictionary<string, ArtistImage?>> GetImagesMapAsync(IReadOnlyList<string> names, CancellationToken ct = default);

    /// <summary>
    /// One background refresh pass for a known artist: walks enabled <see cref="IArtistImageProvider"/>
    /// modules in runtime priority order (each hit verified by name before it's trusted) and upserts
    /// the cache row. Only ever called off the HTTP request path, by the prefetch worker.
    /// </summary>
    Task RefreshAsync(string name, CancellationToken ct = default);
}

/// <summary>A cached portrait URL (null when none), and whether a background lookup was just queued for it.</summary>
public readonly record struct ArtistImageLookup(string? Url, bool Pending);

public sealed class ArtistImageService : IArtistImageService
{
    /// <summary>Longest artist name that is looked up; longer input is rejected without a lookup.</summary>
    internal const int MaxNameLength = 200;

    private readonly MusicHoarderDbContext _db;
    private readonly IReadOnlyList<IArtistImageProvider> _providers;
    private readonly IKnownArtistIndex _knownArtists;
    private readonly IArtistImagePrefetcher _prefetcher;
    private readonly IOptions<MusicEnricherOptions> _options;
    private readonly IProviderRegistry _providerRegistry;
    private readonly ILogger<ArtistImageService> _logger;

    private readonly record struct FetchResult(
        string? Url,
        string? UrlLarge,
        string? Source,
        bool HigherPriorityRateLimited = false,
        bool Skipped = false);

    [ActivatorUtilitiesConstructor]
    public ArtistImageService(
        MusicHoarderDbContext db,
        IEnumerable<IArtistImageProvider> providers,
        IKnownArtistIndex knownArtists,
        IArtistImagePrefetcher prefetcher,
        IOptions<MusicEnricherOptions> options,
        IProviderRegistry providerRegistry,
        ILogger<ArtistImageService> logger)
    {
        _db = db;
        _providers = providers.ToList();
        _knownArtists = knownArtists;
        _prefetcher = prefetcher;
        _options = options;
        _providerRegistry = providerRegistry;
        _logger = logger;
    }

    /// <summary>Direct constructor for legacy tests that wire Spotify + Deezer clients manually without DI.</summary>
    public ArtistImageService(
        MusicHoarderDbContext db,
        IDeezerCatalogService deezer,
        ISpotifyCatalogSearchService spotifyCatalog,
        ISpotifyAppCredentialsProvider spotifyCredentials,
        IKnownArtistIndex knownArtists,
        IArtistImagePrefetcher prefetcher,
        IOptions<MusicEnricherOptions> options,
        ILogger<ArtistImageService> logger,
        IProviderRegistry? providerRegistry = null)
    {
        _db = db;
        _providers =
        [
            new SpotifyArtistImageProvider(spotifyCatalog, spotifyCredentials),
            new DeezerArtistImageProvider(deezer),
        ];
        _knownArtists = knownArtists;
        _prefetcher = prefetcher;
        _options = options;
        _providerRegistry = providerRegistry ?? CreateDefaultRegistry(options);
        _logger = logger;
    }

    public async Task<string?> GetImageUrlAsync(string name, bool large = false, CancellationToken ct = default) =>
        (await LookupAsync(name, large, ct)).Url;

    public async Task<ArtistImageLookup> LookupAsync(string name, bool large = false, CancellationToken ct = default)
    {
        var opts = _options.Value;
        if (string.IsNullOrWhiteSpace(name)
            || !await _providerRegistry.HasAnyEnabledAsync(ProviderCategory.ArtistImage, ct))
            return default;

        var normalized = TitleNormalizer.NormalizeForDedup(name);
        if (normalized.Length == 0 || name.Length > MaxNameLength)
            return default;

        var cached = await _db.ArtistImages.AsNoTracking()
            .FirstOrDefaultAsync(a => a.NormalizedName == normalized, ct);

        if (cached is null)
        {
            // No row yet: only names of artists actually in a library (or followed) may trigger a
            // provider lookup — anything else gets a plain 404. The lookup itself happens in the
            // background, so this request stays fast no matter what the providers are doing.
            if (!_knownArtists.IsKnown(normalized))
                return default;
            _prefetcher.Enqueue(name);
            return new ArtistImageLookup(null, Pending: true);
        }

        var stale = IsStale(cached, opts, DateTime.UtcNow);
        if (stale)
            _prefetcher.Enqueue(cached.DisplayName);

        // Stale-while-revalidate: serve the cached portrait immediately; the enqueued refresh
        // upgrades the row in the background.
        return new ArtistImageLookup(
            large ? cached.ImageUrlLarge ?? cached.ImageUrl : cached.ImageUrl,
            Pending: stale);
    }

    public async Task<IReadOnlyDictionary<string, ArtistImage?>> GetImagesMapAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        var result = new Dictionary<string, ArtistImage?>(names.Count, StringComparer.Ordinal);
        if (names.Count == 0 || !await _providerRegistry.HasAnyEnabledAsync(ProviderCategory.ArtistImage, ct))
        {
            foreach (var name in names)
                result[name] = null;
            return result;
        }

        var opts = _options.Value;
        var now = DateTime.UtcNow;

        var byNormalized = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
            {
                result[name] = null;
                continue;
            }
            var normalized = TitleNormalizer.NormalizeForDedup(name);
            if (normalized.Length == 0)
            {
                result[name] = null;
                continue;
            }
            if (!byNormalized.TryGetValue(normalized, out var list))
                byNormalized[normalized] = list = [];
            list.Add(name);
        }

        var keys = byNormalized.Keys.ToList();
        if (keys.Count > 0)
        {
            var rows = await _db.ArtistImages.AsNoTracking()
                .Where(a => keys.Contains(a.NormalizedName))
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                foreach (var name in byNormalized[row.NormalizedName])
                    result[name] = row;
                if (IsStale(row, opts, now))
                    _prefetcher.Enqueue(row.DisplayName);
            }
        }

        // Names with no row: enqueue the known ones (the rest are 404s by design), report null.
        foreach (var pair in byNormalized)
        {
            if (result.TryGetValue(pair.Value[0], out var row) && row is not null)
                continue;
            if (_knownArtists.IsKnown(pair.Key))
            {
                var display = _knownArtists.DisplayNameFor(pair.Key) ?? pair.Value[0];
                _prefetcher.Enqueue(display);
            }
            foreach (var name in pair.Value)
                result[name] = null;
        }

        return result;
    }

    /// <inheritdoc />
    public async Task RefreshAsync(string name, CancellationToken ct = default)
    {
        var opts = _options.Value;
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
            return;

        if (!await _providerRegistry.HasAnyEnabledAsync(ProviderCategory.ArtistImage, ct))
            return;

        var normalized = TitleNormalizer.NormalizeForDedup(name);
        if (normalized.Length == 0)
            return;

        // The prefetch worker owns the authoritative gate; a name that is not a library/followed
        // artist never reaches a provider.
        if (!_knownArtists.IsKnown(normalized))
            return;

        var now = DateTime.UtcNow;
        var cached = await _db.ArtistImages.FirstOrDefaultAsync(a => a.NormalizedName == normalized, ct);
        if (cached is not null && !IsStale(cached, opts, now))
            return;

        var result = await FetchAsync(name, hasFallbackUrl: cached?.ImageUrl is not null, ct);
        if (result.Skipped)
            return;

        if (result.HigherPriorityRateLimited)
        {
            if (cached?.ImageUrl is not null)
            {
                // A higher-priority provider couldn't answer yet — keep the existing cached portrait
                // without re-stamping FetchedAtUtc so this artist still upgrades once the limit clears.
                return;
            }

            if (result.Url is null)
                return;

            if (cached is null)
            {
                cached = new ArtistImage { NormalizedName = normalized, DisplayName = name.Trim() };
                _db.ArtistImages.Add(cached);
            }

            // Serve the lower-priority fallback now, but leave the row invalidated (UnixEpoch) so it
            // upgrades to the preferred provider once the rate limit clears.
            cached.ImageUrl = result.Url;
            cached.ImageUrlLarge = result.UrlLarge;
            cached.Source = result.Source;
            cached.FetchedAtUtc = DateTime.UnixEpoch;
            await SaveBestEffortAsync(ct);
            return;
        }

        if (cached is null)
        {
            cached = new ArtistImage { NormalizedName = normalized, DisplayName = name.Trim() };
            _db.ArtistImages.Add(cached);
        }
        else if (result.Url is null && cached.ImageUrl is not null)
        {
            // A refresh that finds nothing keeps the old URL (CDN links usually still resolve) but
            // re-stamps the row so we don't hammer providers on every sweep.
            cached.FetchedAtUtc = now;
            await SaveBestEffortAsync(ct);
            return;
        }

        cached.ImageUrl = result.Url;
        cached.ImageUrlLarge = result.UrlLarge;
        cached.Source = result.Source;
        cached.FetchedAtUtc = now;
        await SaveBestEffortAsync(ct);
    }

    internal static bool IsStale(ArtistImage cached, MusicEnricherOptions opts, DateTime now) =>
        IsStale(cached.FetchedAtUtc, cached.ImageUrl is not null, opts, now);

    internal static bool IsStale(DateTime fetchedAtUtc, bool hasImage, MusicEnricherOptions opts, DateTime now)
    {
        // Rows explicitly invalidated (e.g. provider priority migration or higher-priority rate-limit
        // fallback) always refresh once, even when periodic refresh is disabled (0).
        if (fetchedAtUtc <= DateTime.UnixEpoch)
            return true;

        var retryDays = hasImage ? opts.ArtistImageRefreshDays : opts.ArtistImageNotFoundRetryDays;
        return retryDays > 0 && fetchedAtUtc <= now.AddDays(-retryDays);
    }

    private async Task<FetchResult> FetchAsync(string name, bool hasFallbackUrl, CancellationToken ct)
    {
        var enabled = await _providerRegistry
            .GetEnabledAsync(ProviderCategory.ArtistImage, _providers, p => p.ModuleId, ct)
            .ConfigureAwait(false);
        if (enabled.Count == 0)
            return new FetchResult(null, null, null, Skipped: true);

        var higherPriorityRateLimited = false;
        foreach (var provider in enabled)
        {
            try
            {
                var hit = await provider.FetchAsync(name, ct).ConfigureAwait(false);
                if (hit is not null)
                    return new FetchResult(hit.Url, hit.UrlLarge, hit.Source, higherPriorityRateLimited);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ProviderRateLimitedException ex)
            {
                higherPriorityRateLimited = true;
                _logger.LogWarning(ex, "{Source} artist image lookup rate limited for {Artist}", provider.Source, name);
                if (hasFallbackUrl)
                    return new FetchResult(null, null, null, HigherPriorityRateLimited: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Source} artist image lookup failed for {Artist}", provider.Source, name);
            }
        }

        return new FetchResult(null, null, null, higherPriorityRateLimited);
    }

    // Concurrent first-time fetches for the same artist race on the unique NormalizedName index;
    // the loser's insert fails, which is fine — the winner's row is already there for the retry.
    private async Task<bool> SaveBestEffortAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex)
        {
            _logger.LogDebug(ex, "Artist image cache write lost a concurrency race; the winner's row stands");
            return false;
        }
    }

    private static StaticProviderRegistry CreateDefaultRegistry(IOptions<MusicEnricherOptions> options) =>
        new StaticProviderRegistry()
            .Register(ProviderModuleIds.ArtistImageSpotify, ProviderCategory.ArtistImage, 100, options.Value.EnableArtistImages)
            .Register(ProviderModuleIds.ArtistImageDeezer, ProviderCategory.ArtistImage, 200, options.Value.EnableArtistImages);
}
