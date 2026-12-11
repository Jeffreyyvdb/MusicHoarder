using System.Linq.Expressions;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Sharing;

/// <summary>
/// Resolved lyrics display flags for shared library rows and public share tracklists.
/// </summary>
internal readonly record struct ResolvedLyricsDisplayFlags(
    bool HasSyncedLyrics,
    bool HasPlainLyrics,
    bool IsInstrumental);

/// <summary>
/// Projected lyrics presence fields selected from <see cref="SongMetadata"/> without detoasting
/// raw lyrics text columns.
/// </summary>
internal sealed record ProjectedLyricsPresence
{
    public LyricsStatus LyricsStatus { get; init; }
    public bool? IsInstrumental { get; init; }
    public PreferredLyricsSource PreferredLyricsSource { get; init; }
    public bool HasNonBlankSyncedLyrics { get; init; }
    public bool HasNonBlankPlainLyrics { get; init; }
    public bool HasNonBlankTranscribedSyncedLyrics { get; init; }
    public bool HasNonBlankTranscribedPlainLyrics { get; init; }

    public ResolvedLyricsDisplayFlags ResolveDisplayFlags()
    {
        var hasOfficialWords = HasNonBlankSyncedLyrics || HasNonBlankPlainLyrics;
        var hasTranscribedWords = HasNonBlankTranscribedSyncedLyrics || HasNonBlankTranscribedPlainLyrics;
        var useTranscribed = SongMetadata.ComputeUseTranscribedForDisplay(
            LyricsStatus,
            hasTranscribedWords,
            PreferredLyricsSource,
            hasOfficialWords);

        var hasSyncedLyrics = useTranscribed ? HasNonBlankTranscribedSyncedLyrics : HasNonBlankSyncedLyrics;
        var hasPlainLyrics = useTranscribed ? HasNonBlankTranscribedPlainLyrics : HasNonBlankPlainLyrics;
        var isInstrumental = SongMetadata.ComputeShowsAsInstrumental(
            LyricsStatus,
            IsInstrumental,
            hasDisplayWords: hasSyncedLyrics || hasPlainLyrics);

        return new ResolvedLyricsDisplayFlags(hasSyncedLyrics, hasPlainLyrics, isInstrumental);
    }
}

/// <summary>
/// Shares the TOAST-guarded SQL lyrics presence projection across <see cref="SharedSongProjection"/>
/// and public share tracklists by inlining <see cref="PresenceSelector"/> into caller selectors
/// before EF Core translates <see cref="Queryable.Select{TSource, TResult}(IQueryable{TSource}, Expression{Func{TSource, TResult}})"/>.
/// </summary>
internal static class SharedLyricsProjection
{
    internal static readonly Expression<Func<SongMetadata, ProjectedLyricsPresence>> PresenceSelector =
        s => new ProjectedLyricsPresence
        {
            LyricsStatus = s.LyricsStatus,
            IsInstrumental = s.IsInstrumental,
            PreferredLyricsSource = s.PreferredLyricsSource,
            HasNonBlankSyncedLyrics = s.HasNonBlankSyncedLyrics,
            HasNonBlankPlainLyrics = s.HasNonBlankPlainLyrics,
            // Guarded with HasTranscribedLyrics so PostgreSQL short-circuits and never detoasts
            // Transcribed* text columns for rows without a stored transcription.
            // Keep the ternary form so EF Core translates it to SQL CASE WHEN rather than AND.
#pragma warning disable IDE0075
            HasNonBlankTranscribedSyncedLyrics = s.HasTranscribedLyrics
                ? !string.IsNullOrWhiteSpace(s.TranscribedSyncedLyrics)
                : false,
            HasNonBlankTranscribedPlainLyrics = s.HasTranscribedLyrics
                ? !string.IsNullOrWhiteSpace(s.TranscribedPlainLyrics)
                : false,
#pragma warning restore IDE0075
        };

    public static IQueryable<T> ProjectWithLyrics<T>(
        IQueryable<SongMetadata> query,
        Expression<Func<SongMetadata, ProjectedLyricsPresence, T>> selector)
    {
        var songParam = selector.Parameters[0];
        var lyricsParam = selector.Parameters[1];
        var inlinedLyrics = new ParameterReplacer(PresenceSelector.Parameters[0], songParam)
            .Visit(PresenceSelector.Body);
        var body = new ParameterReplacer(lyricsParam, inlinedLyrics)
            .Visit(selector.Body);

        return query.Select(Expression.Lambda<Func<SongMetadata, T>>(body, songParam));
    }

    private sealed class ParameterReplacer(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == from ? to : base.VisitParameter(node);
    }
}
