using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.History;

/// <summary>
/// Turns the destination-write log (<see cref="LibraryWriteEvent"/>) into feed entries. The History
/// feed reads it through <see cref="Sources.LibraryWriteActivitySource"/>, and the album timeline
/// (<c>GET /api/albums/timeline</c>) calls <see cref="RollUp"/> on the album's own events.
/// </summary>
internal static class LibraryWriteRollUp
{
    private const int MaxWindowRows = 5000;

    /// <summary>
    /// Groups raw destination-write events into the layered summaries the feed shows. Cover writes are
    /// their own album-level summary; track-tag writes are split per album folder into consolidation /
    /// artist-rename / year-correction / tag-rewrite buckets, each carrying its underlying field changes
    /// for the expand.
    /// <para><b>Shared contract.</b> <c>GET /api/albums/timeline</c> calls this directly and depends on
    /// the exact <see cref="HistorySummary.Kind"/> strings, the <see cref="HistorySummary.Id"/> shape
    /// (it is the dialog's list key) and the headline prose. Add new event types as new sources rather
    /// than reshaping this.</para>
    /// </summary>
    internal static List<HistorySummary> RollUp(
        IReadOnlyList<LibraryWriteEvent> events, IReadOnlyDictionary<int, string?> titleById)
    {
        var summaries = new List<HistorySummary>();

        foreach (var coverGroup in events
            .Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten)
            .GroupBy(e => e.AlbumFolder ?? ""))
        {
            var latest = coverGroup.MaxBy(e => e.WrittenAtUtc)!;
            summaries.Add(new HistorySummary(
                Id: StableId("cover", latest.AlbumFolder, null, null),
                Kind: "cover",
                // Cover writes are real destination writes, but a reader looking for artwork looks
                // under Artwork — so the write-event rollup lends this one entry to that chip.
                Category: ActivityCategory.Artwork,
                Headline: $"Cover art added for {Quote(latest.Album)}",
                Detail: DescribeCoverSource(latest.NewValue),
                Tint: ActivityTint.Info,
                AlbumArtist: latest.AlbumArtist,
                Album: latest.Album,
                SongId: latest.SongId,
                TrackTitle: null,
                TrackCount: 1,
                LatestWrittenAtUtc: latest.WrittenAtUtc,
                RunId: latest.RunId,
                Changes: [ToRawChange(latest, titleById)]));
        }

        var trackEvents = events.Where(e => e.Kind == LibraryWriteEventKind.TrackTagsWritten).ToList();
        foreach (var albumGroup in trackEvents.GroupBy(e => e.AlbumFolder ?? ""))
        {
            var albumFolder = albumGroup.Key;
            var albumArtist = albumGroup.First().AlbumArtist;
            var album = albumGroup.First().Album;

            var byField = albumGroup.ToLookup(e => Classify(e.FieldName));

            // Consolidation: album-identity churn across the folder's tracks.
            var consolidation = byField["consolidation"].ToList();
            if (consolidation.Count > 0)
            {
                var trackCount = consolidation.Select(e => e.SongId).Distinct().Count();
                var releaseCount = consolidation
                    .Where(e => e.FieldName == "MusicBrainzReleaseId" && e.OldValue is not null)
                    .Select(e => e.OldValue).Distinct().Count();
                var headline = releaseCount > 1
                    ? $"Album {Quote(album)} consolidated from {releaseCount} releases across {Plural(trackCount, "track")}"
                    : $"Album {Quote(album)} consolidated across {Plural(trackCount, "track")}";
                summaries.Add(BuildSummary("consolidation", headline, albumFolder, albumArtist, album, trackCount, consolidation, titleById));
            }

            // Artist rename: group by old → new.
            foreach (var rename in byField["artist"]
                .GroupBy(e => (e.OldValue, e.NewValue)))
            {
                var trackCount = rename.Select(e => e.SongId).Distinct().Count();
                var headline = rename.Key.OldValue is null
                    ? $"Artist set to {Quote(rename.Key.NewValue)} on {Plural(trackCount, "track")}"
                    : $"Artist renamed {Quote(rename.Key.OldValue)} → {Quote(rename.Key.NewValue)} on {Plural(trackCount, "track")}";
                summaries.Add(BuildSummary("artist-rename", headline, albumFolder, albumArtist, album, trackCount, rename.ToList(), titleById));
            }

            // Year correction: group by old → new.
            foreach (var year in byField["year"]
                .GroupBy(e => (e.OldValue, e.NewValue)))
            {
                var trackCount = year.Select(e => e.SongId).Distinct().Count();
                var headline = year.Key.OldValue is null
                    ? $"Year set to {year.Key.NewValue} for {Quote(album)}"
                    : $"Year corrected {year.Key.OldValue} → {year.Key.NewValue} for {Quote(album)}";
                summaries.Add(BuildSummary("year-correction", headline, albumFolder, albumArtist, album, trackCount, year.ToList(), titleById));
            }

            // Everything else: a generic tag rewrite.
            var tags = byField["tags"].ToList();
            if (tags.Count > 0)
            {
                var trackCount = tags.Select(e => e.SongId).Distinct().Count();
                summaries.Add(BuildSummary(
                    "tags",
                    $"Tags updated on {Plural(trackCount, "track")} of {Quote(album)}",
                    albumFolder, albumArtist, album, trackCount, tags, titleById));
            }
        }

        return summaries
            .OrderByDescending(s => s.LatestWrittenAtUtc)
            .ToList();
    }

    /// <summary>Loads the destination-write window the feed and the album timeline both roll up.</summary>
    internal static async Task<(List<LibraryWriteEvent> Events, Dictionary<int, string?> Titles)> LoadWriteEventsAsync(
        MusicHoarderDbContext db, ActivityWindow window, CancellationToken ct)
    {
        var events = await db.LibraryWriteEvents
            .AsNoTracking()
            .Where(e => e.WrittenAtUtc >= window.FromUtc && e.WrittenAtUtc <= window.ToUtc)
            .OrderByDescending(e => e.WrittenAtUtc)
            .ThenByDescending(e => e.Id)
            .Take(MaxWindowRows)
            .ToListAsync(ct);

        if (events.Count == 0)
            return (events, new Dictionary<int, string?>());

        var songIds = events.Where(e => e.SongId is not null).Select(e => e.SongId!.Value).Distinct().ToList();
        if (songIds.Count == 0)
            return (events, new Dictionary<int, string?>());

        var titleById = await db.Songs
            .AsNoTracking()
            .Where(s => songIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title })
            .ToDictionaryAsync(s => s.Id, s => s.Title, ct);

        return (events, titleById);
    }

    private static HistorySummary BuildSummary(
        string kind, string headline, string? albumFolder, string? albumArtist, string? album, int trackCount,
        List<LibraryWriteEvent> source, IReadOnlyDictionary<int, string?> titleById)
    {
        var changes = source
            .OrderByDescending(e => e.WrittenAtUtc)
            .Select(e => ToRawChange(e, titleById))
            .ToList();
        return new HistorySummary(
            // Keyed on the album FOLDER (what RollUp groups by), not the display name: one album can
            // span two folders with the same name (rename/move), and name-keyed ids would collide —
            // producing duplicate keys that crash the timeline/history {#each}.
            Id: StableId(kind, albumFolder, headline, null),
            Kind: kind,
            Category: ActivityCategory.Written,
            Headline: headline,
            Detail: null,
            Tint: ActivityTint.Ok,
            AlbumArtist: albumArtist,
            Album: album,
            SongId: null,
            TrackTitle: null,
            TrackCount: trackCount,
            LatestWrittenAtUtc: source.Max(e => e.WrittenAtUtc),
            RunId: source.First().RunId,
            Changes: changes);
    }

    private static HistoryRawChange ToRawChange(LibraryWriteEvent e, IReadOnlyDictionary<int, string?> titleById)
        => new(
            e.SongId,
            e.SongId is { } id && titleById.TryGetValue(id, out var title) ? title : null,
            e.FieldName ?? "",
            e.OldValue,
            e.NewValue,
            e.IsAlbumIdentityField,
            e.WrittenAtUtc);

    /// <summary>Turns the cover event's <c>NewValue</c> ("written" / "manual" / "fetched:spotify") into feed prose.</summary>
    private static string? DescribeCoverSource(string? newValue) => newValue switch
    {
        null or "" => null,
        "written" => "From the source folder's own artwork",
        "manual" => "Uploaded manually",
        var v when v.StartsWith("fetched:", StringComparison.Ordinal) => $"Fetched from {v["fetched:".Length..]}",
        _ => null,
    };

    private static string Classify(string? field) => field switch
    {
        "Album" or "MusicBrainzReleaseId" or "MusicBrainzReleaseGroupId" => "consolidation",
        "Artist" or "AlbumArtist" or "AlbumArtistMusicBrainzId" => "artist",
        "Year" => "year",
        _ => "tags",
    };

    private static string Quote(string? value) => ActivityText.Quote(value);

    private static string Plural(int count, string noun) => ActivityText.Plural(count, noun);

    private static string StableId(string kind, string? album, string? a, string? b)
        => $"{kind}|{album}|{a}|{b}";
}
