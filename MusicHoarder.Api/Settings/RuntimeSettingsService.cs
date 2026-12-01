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
    private volatile EffectiveSettings? _cache;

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

        if (_providerRegistry is not null)
        {
            _providerRegistry.Changed += OnProviderChanged;
        }
    }

    private void OnProviderChanged(ProviderCategory category)
    {
        if (category is ProviderCategory.Enrichment or ProviderCategory.AiGrading)
            _cache = null;
    }

    public async Task<EffectiveSettings> GetAsync(CancellationToken ct = default)
    {
        if (_cache is { } cached)
            return cached;

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cache is { } again)
                return again;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var row = await db.RuntimeSettings.AsNoTracking().OrderBy(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            _cache = await BuildAsync(row, ct).ConfigureAwait(false);
            return _cache;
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
            var row = await db.RuntimeSettings.OrderBy(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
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

            row.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            if (_providerRegistry is not null)
            {
                if (update.EnableAcoustIdProvider.HasValue)
                    await _providerRegistry.SetEnabledAsync(ProviderModuleIds.EnrichmentAcoustId, update.EnableAcoustIdProvider, ct).ConfigureAwait(false);
                if (update.EnableMusicBrainzWebProvider.HasValue)
                    await _providerRegistry.SetEnabledAsync(ProviderModuleIds.EnrichmentMusicBrainz, update.EnableMusicBrainzWebProvider, ct).ConfigureAwait(false);
                if (update.EnableSpotifyApiProvider.HasValue)
                    await _providerRegistry.SetEnabledAsync(ProviderModuleIds.EnrichmentSpotify, update.EnableSpotifyApiProvider, ct).ConfigureAwait(false);
                if (update.EnableTrackerProvider.HasValue)
                    await _providerRegistry.SetEnabledAsync(ProviderModuleIds.EnrichmentTracker, update.EnableTrackerProvider, ct).ConfigureAwait(false);
                if (update.EnableDeezerProvider.HasValue)
                    await _providerRegistry.SetEnabledAsync(ProviderModuleIds.EnrichmentDeezer, update.EnableDeezerProvider, ct).ConfigureAwait(false);
                if (update.EnableAppleMusicProvider.HasValue)
                    await _providerRegistry.SetEnabledAsync(ProviderModuleIds.EnrichmentAppleMusic, update.EnableAppleMusicProvider, ct).ConfigureAwait(false);
                if (update.QualityGradingEnabled.HasValue)
                    await _providerRegistry.SetEnabledAsync(ProviderModuleIds.AiGradingChat, update.QualityGradingEnabled, ct).ConfigureAwait(false);
            }

            _cache = await BuildAsync(row, ct).ConfigureAwait(false);
            return _cache;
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
            UpdatedAtUtc: row?.UpdatedAtUtc);
    }
}
