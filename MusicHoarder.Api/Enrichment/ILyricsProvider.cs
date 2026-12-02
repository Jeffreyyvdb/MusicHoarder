using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// A single lyrics text source (e.g. LRCLIB, Genius). Implementations are registered in DI and
/// ordered/gated at runtime by <see cref="Providers.IProviderRegistry"/>.
/// </summary>
public interface ILyricsProvider
{
    string ModuleId { get; }
    string Name { get; }

    /// <summary>
    /// True when this provider can supply time-synced lyrics or an instrumental verdict (e.g. LRCLIB).
    /// Plain-text-only providers (e.g. Genius) return <c>false</c> and are skipped on rechecks for
    /// songs that already have plain lyrics.
    /// </summary>
    bool SupportsSyncedLyrics { get; }

    Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default);
}

/// <summary>
/// Outcome of walking the enabled <see cref="ILyricsProvider"/> chain for one song.
/// <see cref="Skipped"/> is true when no eligible lyrics provider is enabled — callers must not
/// record a <see cref="LyricsStatus.NotFound"/> verdict or cooldown in that case.
/// </summary>
public sealed record LyricsFetchOutcome(LyricsResult? Result, bool Skipped = false)
{
    public static readonly LyricsFetchOutcome NoneEnabled = new(null, Skipped: true);
    public static LyricsFetchOutcome Answered(LyricsResult? result) => new(result, Skipped: false);
}

public interface ILyricsFetcher
{
    Task<LyricsFetchOutcome> FetchAsync(SongMetadata song, bool songHasNoLyrics, CancellationToken ct = default);
}
