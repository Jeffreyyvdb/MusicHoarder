using System.Text.Json.Serialization;
using MusicHoarder.Api.Library;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Endpoints;

public static class SettingsEndpoints
{
    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings").WithTags("Settings");

        group.MapGet("", async (
                IRuntimeSettingsService runtimeSettings,
                IOptionsMonitor<MusicEnricherOptions> options,
                IOptions<SpotifyOptions> spotifyOptions,
                IOptionsMonitor<QualityGradingOptions> qualityOptions,
                ILyricsTranscriptionService lyricsTranscriber,
                ILyricsTranslationService lyricsTranslator,
                ICurrentUserAccessor currentUser,
                HttpContext context,
                CancellationToken ct) =>
            {
                var effective = await runtimeSettings.GetAsync(ct);
                var opts = options.CurrentValue;
                // Configured paths are host-level (not tenant-scoped). On a public instance a demo
                // user must not learn the owner's filesystem layout, so blank them for non-owners.
                // Provider toggles are harmless to surface.
                var isOwner = currentUser.User?.IsAdmin == true;
                var q = qualityOptions.CurrentValue;
                // "Configured" = a key + base URL exist on the server, independent of the runtime
                // Enabled toggle — lets the UI tell "you turned it off" apart from "no key set".
                var qualityConfigured = q.HasCredentials;
                var transcriptionAvailable = await lyricsTranscriber.IsAvailableAsync(ct);
                var translationAvailable = await lyricsTranslator.IsAvailableAsync(ct);
                return Results.Ok(new SettingsResponse(
                    Paths: isOwner
                        ? new PathsView(
                            SourceDirectory: opts.SourceDirectory,
                            DestinationDirectory: opts.DestinationDirectory,
                            FpcalcPath: opts.FpcalcPath,
                            DownloadDirectory: string.IsNullOrWhiteSpace(opts.DownloadDirectory) ? null : opts.DownloadDirectory)
                        : new PathsView(string.Empty, string.Empty, string.Empty),
                    Providers: new ProvidersView(
                        AcoustId: effective.EnableAcoustIdProvider,
                        MusicBrainzWeb: effective.EnableMusicBrainzWebProvider,
                        SpotifyApi: effective.EnableSpotifyApiProvider,
                        Tracker: effective.EnableTrackerProvider,
                        Deezer: effective.EnableDeezerProvider,
                        AppleMusic: effective.EnableAppleMusicProvider),
                    Spotify: new SpotifyView(
                        OAuthRedirectBaseUrl: spotifyOptions.Value.OAuthRedirectBaseUrl,
                        Scopes: SpotifyOAuthService.Scopes,
                        RedirectUri: SpotifyRedirectUriResolver.Resolve(
                            spotifyOptions.Value, context.Request.Scheme, context.Request.Host.ToString())),
                    QualityGrading: new QualityGradingView(
                        Enabled: effective.QualityGradingEnabled,
                        Configured: qualityConfigured),
                    // Experimental AI lyrics transcription: only "enabled" when a transcription provider
                    // (key + base URL) is configured on the server AND the runtime module is enabled.
                    // AutoSyncChosen false means nobody has decided about background AI sync yet, which is
                    // when the web app asks the admin.
                    LyricsTranscription: new LyricsTranscriptionView(
                        Enabled: transcriptionAvailable,
                        AutoSync: effective.LyricsAutoSyncEnabled,
                        AutoSyncChosen: effective.LyricsAutoSyncChosen),
                    // Lyrics pronunciation + translation rides on the QualityGrading OpenRouter creds
                    // and the runtime lyrics:ai-translation module switch.
                    LyricsTranslation: new LyricsTranslationView(
                        Enabled: translationAvailable),
                    // Wishlist downloads: Enabled is the deploy-time feature switch (yt-dlp + a writable
                    // download dir); AutoDownload and AlbumCompletion are runtime toggles the owner flips
                    // from the UI. The UI shows both only when the feature is enabled — album completion
                    // rides the same downloader, so it is meaningless without it.
                    Downloads: new DownloadsView(
                        Enabled: opts.EnableWishlistDownloads,
                        AutoDownload: effective.AutoDownloadWishlist,
                        AlbumCompletion: effective.AlbumCompletionEnabled,
                        ReleaseStagedSources: effective.ReleaseStagedSourcesEnabled,
                        AutoDownloadMusicVideos: effective.AutoDownloadMusicVideos,
                        AutomaticExplicitUpgrades: effective.AutomaticExplicitUpgradesEnabled),
                    // Hosted storage keeps files by content hash, so there are no paths to choose there. A
                    // template can hold folder names of the host, which only an admin may see.
                    LibraryOutput: !isOwner || opts.StorageMode == StorageMode.Hosted
                        ? null
                        : new LibraryOutputView(effective.LibraryPath.Source, LibraryPathTemplate.Default.Source),
                    UpdatedAtUtc: effective.UpdatedAtUtc,
                    SetupWizardCompleted: effective.SetupWizardCompleted));
            })
            .WithName("GetSettings")
            .WithSummary("Returns the effective runtime settings (paths, provider toggles, Spotify metadata).");

        group.MapPut("", async (
                SettingsUpdateRequest request,
                IRuntimeSettingsService runtimeSettings,
                CancellationToken ct) =>
            {
                LibraryPathTemplate? libraryPath = null;
                if (request.LibraryOutput?.PathTemplate is { } typed && !LibraryPathTemplate.TryParse(typed, out libraryPath, out var problem))
                    return Results.BadRequest(new { message = problem });

                var update = new RuntimeSettingsUpdate
                {
                    EnableAcoustIdProvider = request.Providers?.AcoustId,
                    EnableMusicBrainzWebProvider = request.Providers?.MusicBrainzWeb,
                    EnableSpotifyApiProvider = request.Providers?.SpotifyApi,
                    EnableTrackerProvider = request.Providers?.Tracker,
                    EnableDeezerProvider = request.Providers?.Deezer,
                    EnableAppleMusicProvider = request.Providers?.AppleMusic,
                    QualityGradingEnabled = request.QualityGrading?.Enabled,
                    AutoDownloadWishlist = request.Downloads?.AutoDownload,
                    AlbumCompletionEnabled = request.Downloads?.AlbumCompletion,
                    ReleaseStagedSourcesEnabled = request.Downloads?.ReleaseStagedSources,
                    AutoDownloadMusicVideos = request.Downloads?.AutoDownloadMusicVideos,
                    AutomaticExplicitUpgradesEnabled = request.Downloads?.AutomaticExplicitUpgrades,
                    LyricsAutoSyncEnabled = request.LyricsTranscription?.AutoSync,
                    SetupWizardCompleted = request.SetupWizardCompleted,
                    LibraryPath = libraryPath,
                };

                var effective = await runtimeSettings.UpdateAsync(update, ct);
                return Results.Ok(new
                {
                    providers = new ProvidersView(
                        effective.EnableAcoustIdProvider,
                        effective.EnableMusicBrainzWebProvider,
                        effective.EnableSpotifyApiProvider,
                        effective.EnableTrackerProvider,
                        effective.EnableDeezerProvider,
                        effective.EnableAppleMusicProvider),
                    qualityGrading = new { enabled = effective.QualityGradingEnabled },
                    downloads = new
                    {
                        autoDownload = effective.AutoDownloadWishlist,
                        albumCompletion = effective.AlbumCompletionEnabled,
                        releaseStagedSources = effective.ReleaseStagedSourcesEnabled,
                        autoDownloadMusicVideos = effective.AutoDownloadMusicVideos,
                        automaticExplicitUpgrades = effective.AutomaticExplicitUpgradesEnabled,
                    },
                    lyricsTranscription = new
                    {
                        autoSync = effective.LyricsAutoSyncEnabled,
                        autoSyncChosen = effective.LyricsAutoSyncChosen,
                    },
                    setupWizardCompleted = effective.SetupWizardCompleted,
                    libraryOutput = new LibraryOutputView(effective.LibraryPath.Source, LibraryPathTemplate.Default.Source),
                    updatedAtUtc = effective.UpdatedAtUtc,
                });
            })
            .WithName("UpdateSettings")
            .WithSummary("Updates the persisted runtime settings overlay (provider toggles, quality grading, downloads, lyrics auto-sync and library paths). Takes effect on the next enrichment cycle.")
            .RequireAdmin();

        group.MapPost("/library-path/example", (LibraryPathRequest request, IDestinationPathResolver paths, IOptionsMonitor<MusicEnricherOptions> enricher) =>
                LibraryPathTemplate.TryParse(request.PathTemplate, out var template, out var problem)
                    ? new LibraryPathExample(null, LibraryPathSamples.Render(template, paths, enricher.CurrentValue.DestinationDirectory))
                    : new LibraryPathExample(problem, []))
            .WithName("ExampleLibraryPath")
            .WithSummary("Checks a library path template and shows it on a few made-up tracks.")
            .RequireAdmin();

        group.MapPost("/library-path/changes", async (LibraryPathRequest request, LibraryFileMover mover, CancellationToken ct) =>
                LibraryPathTemplate.TryParse(request.PathTemplate, out var template, out var problem)
                    ? Results.Ok(await mover.PreviewAsync(template, ct))
                    : Results.BadRequest(new { message = problem }))
            .WithName("PreviewLibraryPathChanges")
            .WithSummary("How many library files a path template would move, with examples. Moves nothing.")
            .RequireAdmin();

        var providersGroup = group.MapGroup("/providers").RequireAdmin();

        providersGroup.MapGet("", GetProviders)
            .WithName("GetProviderModules")
            .WithSummary("Lists every runtime-toggleable provider module grouped by capability, with fallback order and readiness.");

        providersGroup.MapPut("/{id}", UpdateProvider)
            .WithName("UpdateProviderModule")
            .WithSummary("Enables, disables, or resets (enabled: null) a single provider module at runtime.");

        providersGroup.MapPut("/categories/{category}/order", ReorderCategory)
            .WithName("ReorderProviderCategory")
            .WithSummary("Sets the runtime fallback priority order for a capability category.");

        providersGroup.MapPost("/categories/{category}/reset", ResetCategory)
            .WithName("ResetProviderCategory")
            .WithSummary("Resets all enabled and priority overrides in a category back to configured defaults.");

        return app;
    }

    internal static async Task<IResult> GetProviders(IProviderRegistry registry, CancellationToken ct)
    {
        var all = await registry.GetAllAsync(ct);
        var byCategory = all.GroupBy(s => s.Category).ToDictionary(g => g.Key, g => g.ToList());
        var categories = ProviderCategories.All
            .Where(c => byCategory.ContainsKey(c.Category))
            .Select(c => ToCategoryDto(c, byCategory[c.Category]))
            .ToList();
        return Results.Ok(new ProviderCatalogResponse(categories));
    }

    internal static async Task<IResult> UpdateProvider(
        string id,
        UpdateProviderModuleRequest request,
        IProviderRegistry registry,
        CancellationToken ct)
    {
        var updated = await registry.SetEnabledAsync(id, request.Enabled, ct);
        return updated is null
            ? Results.NotFound(new { message = $"Unknown provider module '{id}'." })
            : Results.Ok(ToModuleDto(updated));
    }

    internal static async Task<IResult> ReorderCategory(
        string category,
        ReorderProviderCategoryRequest request,
        IProviderRegistry registry,
        CancellationToken ct)
    {
        if (!ProviderCategories.TryParse(category, out var parsed))
            return Results.NotFound(new { message = $"Unknown provider category '{category}'." });

        if (request?.Order is not { Count: > 0 })
            return Results.BadRequest(new { message = "order must contain at least one provider id." });

        try
        {
            var states = await registry.ReorderCategoryAsync(parsed, request.Order, ct);
            return Results.Ok(ToCategoryDto(ProviderCategories.Get(parsed), states));
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }

    internal static async Task<IResult> ResetCategory(
        string category,
        IProviderRegistry registry,
        CancellationToken ct)
    {
        if (!ProviderCategories.TryParse(category, out var parsed))
            return Results.NotFound(new { message = $"Unknown provider category '{category}'." });

        var states = await registry.ResetCategoryAsync(parsed, ct);
        return Results.Ok(ToCategoryDto(ProviderCategories.Get(parsed), states));
    }

    private static ProviderCategoryDto ToCategoryDto(
        ProviderCategoryInfo info, IReadOnlyList<ProviderModuleState> states) =>
        new(
            Id: info.Id,
            Label: info.Label,
            Description: info.Description,
            SupportsOrdering: info.SupportsOrdering,
            Providers: states.Select(ToModuleDto).ToList());

    private static ProviderModuleDto ToModuleDto(ProviderModuleState state) =>
        new(
            Id: state.Id,
            Category: ProviderCategories.Get(state.Category).Id,
            DisplayName: state.DisplayName,
            Description: state.Description,
            Enabled: state.Enabled,
            DefaultEnabled: state.DefaultEnabled,
            EnabledOverridden: state.EnabledOverridden,
            Priority: state.Priority,
            DefaultPriority: state.DefaultPriority,
            PriorityOverridden: state.PriorityOverridden,
            SupportsOrdering: state.SupportsOrdering,
            Ready: state.Readiness.IsReady,
            ReadinessReason: state.Readiness.Reason,
            UpdatedAtUtc: state.UpdatedAtUtc,
            SettingsTab: state.Readiness.SettingsTab,
            SettingsGroup: state.Readiness.SettingsGroup);
}

public sealed record SettingsResponse(
    PathsView Paths,
    ProvidersView Providers,
    SpotifyView Spotify,
    QualityGradingView QualityGrading,
    LyricsTranscriptionView LyricsTranscription,
    LyricsTranslationView LyricsTranslation,
    DownloadsView Downloads,
    LibraryOutputView? LibraryOutput,
    DateTime? UpdatedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool SetupWizardCompleted = false);

public sealed record PathsView(
    string SourceDirectory,
    string DestinationDirectory,
    string FpcalcPath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? DownloadDirectory = null);
public sealed record ProvidersView(bool AcoustId, bool MusicBrainzWeb, bool SpotifyApi, bool Tracker, bool Deezer, bool AppleMusic);
public sealed record SpotifyView(string OAuthRedirectBaseUrl, IReadOnlyList<string> Scopes, string RedirectUri);
public sealed record QualityGradingView(bool Enabled, bool Configured);
public sealed record LyricsTranscriptionView(bool Enabled, bool AutoSync, bool AutoSyncChosen);
public sealed record LyricsTranslationView(bool Enabled);
public sealed record DownloadsView(
    bool Enabled, bool AutoDownload, bool AlbumCompletion, bool ReleaseStagedSources, bool AutoDownloadMusicVideos,
    bool AutomaticExplicitUpgrades = true);

/// <param name="PathTemplate">The <see cref="Library.LibraryPathTemplate"/> in use.</param>
public sealed record LibraryOutputView(string PathTemplate, string DefaultPathTemplate);

/// <param name="Error">Why the template cannot be used, or null.</param>
/// <param name="Paths">What it makes of a few made-up tracks, without the destination folder.</param>
public sealed record LibraryPathExample(string? Error, IReadOnlyList<string> Paths);
public sealed record LibraryPathRequest(string? PathTemplate);

public sealed record SettingsUpdateRequest(
    ProvidersUpdate? Providers,
    QualityGradingUpdate? QualityGrading,
    DownloadsUpdate? Downloads,
    LyricsTranscriptionUpdate? LyricsTranscription = null,
    bool? SetupWizardCompleted = null,
    LibraryOutputUpdate? LibraryOutput = null);
public sealed record LibraryOutputUpdate(string? PathTemplate);
public sealed record LyricsTranscriptionUpdate(bool? AutoSync);
public sealed record QualityGradingUpdate(bool? Enabled);
public sealed record DownloadsUpdate(
    bool? AutoDownload, bool? AlbumCompletion, bool? ReleaseStagedSources = null, bool? AutoDownloadMusicVideos = null,
    bool? AutomaticExplicitUpgrades = null);
public sealed record ProvidersUpdate(bool? AcoustId, bool? MusicBrainzWeb, bool? SpotifyApi, bool? Tracker, bool? Deezer, bool? AppleMusic);

public sealed record ProviderCatalogResponse(IReadOnlyList<ProviderCategoryDto> Categories);

public sealed record ProviderCategoryDto(
    string Id,
    string Label,
    string Description,
    bool SupportsOrdering,
    IReadOnlyList<ProviderModuleDto> Providers);

public sealed record ProviderModuleDto(
    string Id,
    string Category,
    string DisplayName,
    string Description,
    bool Enabled,
    bool DefaultEnabled,
    bool EnabledOverridden,
    int Priority,
    int DefaultPriority,
    bool PriorityOverridden,
    bool SupportsOrdering,
    bool Ready,
    string? ReadinessReason,
    DateTime? UpdatedAtUtc,
    string? SettingsTab = null,
    string? SettingsGroup = null);

public sealed record UpdateProviderModuleRequest(bool? Enabled);

public sealed record ReorderProviderCategoryRequest(IReadOnlyList<string> Order);
