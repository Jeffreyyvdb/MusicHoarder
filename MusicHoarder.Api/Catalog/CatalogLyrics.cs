using Microsoft.Extensions.Caching.Memory;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Catalog;

/// <summary>The words of a catalog track, in the fields a library song's lyrics answer has.</summary>
public sealed record CatalogLyricsResponse(
    string? Synced, string? Plain, bool IsInstrumental, string? LyricsOrigin, int? GeniusSongId);

/// <summary>
/// Lyrics for a song that is only being streamed, from the sources a library song's come from. They are kept
/// in memory alone: once the song is in the library, enrichment looks them up against the real file.
/// </summary>
public sealed class CatalogLyrics(IDeezerCatalogService deezer, ILyricsFetcher fetcher, IMemoryCache cache)
{
    private static readonly TimeSpan KeepFound = TimeSpan.FromHours(12);
    // The sources keep gaining lyrics.
    private static readonly TimeSpan KeepNone = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Null when Deezer has no such track; an answer without words when no source has them. Throws when Deezer
    /// or every source could not be reached.
    /// </summary>
    public async Task<CatalogLyricsResponse?> ForAsync(string deezerId, CancellationToken ct)
    {
        var key = $"catalog-lyrics:{deezerId}";
        if (cache.TryGetValue(key, out CatalogLyricsResponse? kept))
            return kept;

        if (await deezer.LookupByIdAsync(deezerId, ct) is not { } track)
            return null;

        // Never saved: the sources take a song, and this carries what they match on.
        var song = new SongMetadata
        {
            SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0,
            LastModifiedUtc = default, IndexedAtUtc = default,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.AlbumName,
            Isrc = track.Isrc,
            DurationSeconds = track.DurationMs > 0 ? (int)Math.Round(track.DurationMs / 1000d) : null,
        };
        var outcome = await fetcher.FetchAsync(song, songHasNoLyrics: true, ct);
        var found = outcome.Result;
        var answer = new CatalogLyricsResponse(
            found?.SyncedLyrics, found?.PlainLyrics, found?.IsInstrumental ?? false, found?.Origin.ToString(), found?.GeniusSongId);

        // With every source switched off nothing was asked, so there is nothing to remember.
        if (!outcome.Skipped)
            cache.Set(key, answer, found is null ? KeepNone : KeepFound);
        return answer;
    }
}
