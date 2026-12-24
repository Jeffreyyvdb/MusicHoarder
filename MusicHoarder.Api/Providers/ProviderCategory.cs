namespace MusicHoarder.Api.Providers;

/// <summary>
/// Capability groups for runtime-toggleable provider modules. A single upstream service (such as
/// Spotify or Deezer) can supply modules in multiple categories, each controlled independently.
/// </summary>
public enum ProviderCategory
{
    Enrichment = 0,
    AlbumTracklist = 1,
    Lyrics = 2,
    AlbumCover = 3,
    ArtistImage = 4,
    Download = 5,
    QualityUpgrade = 6,
    MusicVideo = 7,
    Catalog = 8,
    ArtistDiscography = 9,
    CleanEditReference = 10,
    AiGrading = 11,
    Integrations = 12,
}

public sealed record ProviderCategoryInfo(
    ProviderCategory Category,
    string Id,
    string Label,
    string Description,
    bool SupportsOrdering);

public static class ProviderCategories
{
    public static readonly IReadOnlyList<ProviderCategoryInfo> All =
    [
        new(
            ProviderCategory.Enrichment,
            "enrichment",
            "Song enrichment",
            "Queried during track matching to build multi-source consensus. Priority sets execution order; changes apply from the next enrichment cycle.",
            SupportsOrdering: true),
        new(
            ProviderCategory.AlbumTracklist,
            "albumTracklist",
            "Album tracklists",
            "Fetches full canonical tracklists so album pages show missing tracks and guide album completion.",
            SupportsOrdering: false),
        new(
            ProviderCategory.Lyrics,
            "lyrics",
            "Lyrics",
            "Text providers are tried in fallback order until lyrics are found. AI transcription and translation run separately when enabled and configured.",
            SupportsOrdering: true),
        new(
            ProviderCategory.AlbumCover,
            "albumCover",
            "Album covers",
            "Tried in fallback order when source files have no cover art. Putting Spotify ahead of Cover Art Archive also lets the sweep upgrade CAA covers.",
            SupportsOrdering: true),
        new(
            ProviderCategory.ArtistImage,
            "artistImage",
            "Artist portraits",
            "Tried in fallback order to fetch artist photos for library and artist pages.",
            SupportsOrdering: true),
        new(
            ProviderCategory.Download,
            "download",
            "Song downloads",
            "Tried in fallback order for wishlist items and manual imports until a provider delivers the track.",
            SupportsOrdering: true),
        new(
            ProviderCategory.QualityUpgrade,
            "qualityUpgrade",
            "Quality upgrades",
            "Tried in fallback order when upgrading lossy library tracks to higher-quality or lossless copies, or replacing clean edits with the explicit original.",
            SupportsOrdering: true),
        new(
            ProviderCategory.MusicVideo,
            "musicVideo",
            "Music videos",
            "Searches, probes and downloads companion music videos for Now Playing.",
            SupportsOrdering: false),
        new(
            ProviderCategory.Catalog,
            "catalog",
            "Catalog search & previews",
            "Powers command-palette song search, 30-second clips and full-song auditioning.",
            SupportsOrdering: false),
        new(
            ProviderCategory.ArtistDiscography,
            "artistDiscography",
            "Artist discographies",
            "Lists an artist's full catalog on artist pages and monitors followed artists for new releases.",
            SupportsOrdering: false),
        new(
            ProviderCategory.CleanEditReference,
            "cleanEditReference",
            "Clean-edit references",
            "Reference previews used to detect censored or muted-word versions of library tracks.",
            SupportsOrdering: false),
        new(
            ProviderCategory.AiGrading,
            "aiGrading",
            "AI quality grading",
            "Scores enriched songs and canonical albums with an LLM and optionally runs the shadow decision-model trial.",
            SupportsOrdering: false),
        new(
            ProviderCategory.Integrations,
            "integrations",
            "External integrations",
            "Third-party catalog archives and external media-server sync.",
            SupportsOrdering: false),
    ];

    private static readonly Dictionary<ProviderCategory, ProviderCategoryInfo> ByCategory =
        All.ToDictionary(c => c.Category);

    private static readonly Dictionary<string, ProviderCategory> ById =
        All.ToDictionary(c => c.Id, c => c.Category, StringComparer.OrdinalIgnoreCase);

    public static ProviderCategoryInfo Get(ProviderCategory category) => ByCategory[category];

    public static bool TryParse(string? id, out ProviderCategory category)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            category = default;
            return false;
        }
        return ById.TryGetValue(id.Trim(), out category);
    }
}
