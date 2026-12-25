using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Settings;

public sealed class RuntimeSettingsService : IRuntimeSettingsService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<MusicEnricherOptions> _options;
    private readonly IOptionsMonitor<QualityGradingOptions> _qualityOptions;
    private readonly IOptionsMonitor<LyricsTimingOptions> _lyricsTimingOptions;
    private readonly IProviderRegistry? _providerRegistry;

    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private sealed record CachedSettings(long Version, EffectiveSettings Value);

    private volatile CachedSettings? _cache;
    private long _version;

    public RuntimeSettingsService(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<MusicEnricherOptions> options,
        IOptionsMonitor<QualityGradingOptions> qualityOptions,
        IOptionsMonitor<LyricsTimingOptions> lyricsTimingOptions,
        IProviderRegistry? providerRegistry = null)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _qualityOptions = qualityOptions;
        _lyricsTimingOptions = lyricsTimingOptions;
        _providerRegistry = providerRegistry;

        _providerRegistry?.Changed += OnProviderChanged;
    }

    private void OnProviderChanged(ProviderCategory category)
    {
        if (category is ProviderCategory.Enrichment or ProviderCategory.AiGrading)
            Interlocked.Increment(ref _version);
    }

    public async Task<EffectiveSettings> GetAsync(CancellationToken ct = default)
    {
        if (_cache is { } cached && cached.Version == Volatile.Read(ref _version))
            return cached.Value;

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var version = Volatile.Read(ref _version);
            if (_cache is { } again && again.Version == version)
                return again.Value;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var row = await db.RuntimeSettings.AsNoTracking().OrderBy(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var settings = await BuildAsync(row, ct).ConfigureAwait(false);
            _cache = new CachedSettings(version, settings);
            return settings;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default)
    {
        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            RuntimeSettings? row = null;
            async Task StageSettingsAsync()
            {
                row = await db.RuntimeSettings.OrderBy(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (row == null)
                {
                    row = new RuntimeSettings();
                    db.RuntimeSettings.Add(row);
                }

                if (update.EnableAcoustIdProvider.HasValue) row.EnableAcoustIdProvider = update.EnableAcoustIdProvider;
                if (update.EnableMusicBrainzWebProvider.HasValue) row.EnableMusicBrainzWebProvider = update.EnableMusicBrainzWebProvider;
                if (update.EnableSpotifyApiProvider.HasValue) row.EnableSpotifyApiProvider = update.EnableSpotifyApiProvider;
                if (update.EnableTrackerProvider.HasValue) row.EnableTrackerProvider = update.EnableTrackerProvider;
                if (update.EnableDeezerProvider.HasValue) row.EnableDeezerProvider = update.EnableDeezerProvider;
                if (update.EnableAppleMusicProvider.HasValue) row.EnableAppleMusicProvider = update.EnableAppleMusicProvider;
                if (update.QualityGradingEnabled.HasValue) row.QualityGradingEnabled = update.QualityGradingEnabled;
                if (update.AutoDownloadWishlist.HasValue) row.AutoDownloadWishlist = update.AutoDownloadWishlist;
                if (update.AlbumCompletionEnabled.HasValue) row.AlbumCompletionEnabled = update.AlbumCompletionEnabled;
                if (update.ReleaseStagedSourcesEnabled.HasValue) row.ReleaseStagedSourcesEnabled = update.ReleaseStagedSourcesEnabled;
                if (update.LyricsAutoSyncEnabled.HasValue) row.LyricsAutoSyncEnabled = update.LyricsAutoSyncEnabled;
                if (update.AutoDownloadMusicVideos.HasValue) row.AutoDownloadMusicVideos = update.AutoDownloadMusicVideos;
                if (update.AutomaticExplicitUpgradesEnabled.HasValue) row.AutomaticExplicitUpgradesEnabled = update.AutomaticExplicitUpgradesEnabled;

                row.UpdatedAtUtc = DateTime.UtcNow;
            }

            if (_providerRegistry is ProviderRegistry registry)
            {
                var changedModules = new List<string>();
                void AddIfChanged(string id, bool? enabled)
                {
                    if (enabled.HasValue)
                        changedModules.Add(id);
                }

                AddIfChanged(ProviderModuleIds.EnrichmentAcoustId, update.EnableAcoustIdProvider);
                AddIfChanged(ProviderModuleIds.EnrichmentMusicBrainz, update.EnableMusicBrainzWebProvider);
                AddIfChanged(ProviderModuleIds.EnrichmentSpotify, update.EnableSpotifyApiProvider);
                AddIfChanged(ProviderModuleIds.EnrichmentTracker, update.EnableTrackerProvider);
                AddIfChanged(ProviderModuleIds.EnrichmentDeezer, update.EnableDeezerProvider);
                AddIfChanged(ProviderModuleIds.EnrichmentAppleMusic, update.EnableAppleMusicProvider);
                AddIfChanged(ProviderModuleIds.AiGradingChat, update.QualityGradingEnabled);
                await registry.SaveLegacySettingsAsync(db, StageSettingsAsync, changedModules, ct).ConfigureAwait(false);
            }
            else
            {
                await StageSettingsAsync().ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            Interlocked.Increment(ref _version);
            return await BuildAsync(row, ct).ConfigureAwait(false);
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task<EffectiveSettings> BuildAsync(RuntimeSettings? row, CancellationToken ct)
    {
        var defaults = _options.CurrentValue;
        var qualityDefaults = _qualityOptions.CurrentValue;
        var autoSync = row?.LyricsAutoSyncEnabled ?? _lyricsTimingOptions.CurrentValue.EnableAutoSync;

        var acoustId = _providerRegistry is not null
            ? await _providerRegistry.IsEnabledAsync(ProviderModuleIds.EnrichmentAcoustId, ct).ConfigureAwait(false)
            : row?.EnableAcoustIdProvider ?? defaults.EnableAcoustIdProvider;
        var mbWeb = _providerRegistry is not null
            ? await _providerRegistry.IsEnabledAsync(ProviderModuleIds.EnrichmentMusicBrainz, ct).ConfigureAwait(false)
            : row?.EnableMusicBrainzWebProvider ?? defaults.EnableMusicBrainzWebProvider;
        var spotify = _providerRegistry is not null
            ? await _providerRegistry.IsEnabledAsync(ProviderModuleIds.EnrichmentSpotify, ct).ConfigureAwait(false)
            : row?.EnableSpotifyApiProvider ?? defaults.EnableSpotifyApiProvider;
        var tracker = _providerRegistry is not null
            ? await _providerRegistry.IsEnabledAsync(ProviderModuleIds.EnrichmentTracker, ct).ConfigureAwait(false)
            : row?.EnableTrackerProvider ?? defaults.EnableTrackerProvider;
        var deezer = _providerRegistry is not null
            ? await _providerRegistry.IsEnabledAsync(ProviderModuleIds.EnrichmentDeezer, ct).ConfigureAwait(false)
            : row?.EnableDeezerProvider ?? defaults.EnableDeezerProvider;
        var apple = _providerRegistry is not null
            ? await _providerRegistry.IsEnabledAsync(ProviderModuleIds.EnrichmentAppleMusic, ct).ConfigureAwait(false)
            : row?.EnableAppleMusicProvider ?? defaults.EnableAppleMusicProvider;
        var qualityGrading = _providerRegistry is not null
            ? await _providerRegistry.IsEnabledAsync(ProviderModuleIds.AiGradingChat, ct).ConfigureAwait(false)
            : row?.QualityGradingEnabled ?? qualityDefaults.Enabled;

        return new EffectiveSettings(
            EnableAcoustIdProvider: acoustId,
            EnableMusicBrainzWebProvider: mbWeb,
            EnableSpotifyApiProvider: spotify,
            EnableTrackerProvider: tracker,
            EnableDeezerProvider: deezer,
            EnableAppleMusicProvider: apple,
            QualityGradingEnabled: qualityGrading,
            AutoDownloadWishlist: row?.AutoDownloadWishlist ?? defaults.AutoDownloadWishlist,
            AlbumCompletionEnabled: row?.AlbumCompletionEnabled ?? defaults.EnableAlbumCompletion,
            ReleaseStagedSourcesEnabled: row?.ReleaseStagedSourcesEnabled ?? defaults.ReleaseStagedSourcesAfterBuild,
            LyricsAutoSyncEnabled: autoSync ?? false,
            LyricsAutoSyncChosen: autoSync is not null,
            AutoDownloadMusicVideos: row?.AutoDownloadMusicVideos ?? defaults.AutoDownloadMusicVideos,
            AutomaticExplicitUpgradesEnabled: row?.AutomaticExplicitUpgradesEnabled ?? defaults.EnableAutomaticExplicitUpgrades,
            UpdatedAtUtc: row?.UpdatedAtUtc);
    }
}
