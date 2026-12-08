using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// <see cref="AlbumProjection.Build"/> over every library of up to three rows drawn from a template
/// domain that collides on each grouping input: the destination folder (two files of one folder, a
/// second folder, a root-only path, none), the album spelling (case variants, blank) and the album
/// artist (case variants, blank). Grouping looks only at pairs of keys and folds by name over whole
/// cards, so three rows already reach a merge of three folders.
/// </summary>
public class AlbumProjectionInvariantTests
{
    private sealed record Template(string? Path, string? Album, string? AlbumArtist, int? Year);

    private static readonly DateTime Indexed = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static AlbumTrackRow Row(int id, Template t) => new(
        id, $"f{id}.flac", t.Path, t.Album, t.AlbumArtist, Artist: "Fallback", Artists: null, Title: $"t{id}",
        TrackNumber: id % 2 == 0 ? null : id, t.Year, DurationSeconds: id * 10, FileSizeBytes: id * 100L,
        Genre: null, Label: null, CatalogNumber: null, Upc: null, ReleaseDate: null, MusicBrainzReleaseId: null,
        HasCoverArt: id % 2 == 0, PlayCount: id, LikedAtUtc: null, IsAlbumFill: false, IsBuilt: t.Path is not null,
        IsUnreleased: false, SpotifyAddedAtUtc: null, AcquiredAtUtc: null, LibraryBuiltAtUtc: null, IndexedAtUtc: Indexed.AddDays(id));

    private static IEnumerable<AlbumTrackRow[]> Libraries(IReadOnlyList<Template> templates, int maxRows) =>
        InvariantKit.Sequences(templates, maxRows).Select(ts => ts.Select((t, i) => Row(i + 1, t)).ToArray());

    private static readonly List<Template> StructureDomain =
        (from path in new[] { null, "/m/A/X/1.flac", "/m/A/X/2.flac", "/m/A/Y/1.flac", "/solo" }
         from album in new[] { null, "X", "x" }
         from artist in new[] { null, "A", "a" }
         select new Template(path, album, artist, null)).ToList();

    private static readonly List<Template> YearDomain =
        (from path in new[] { null, "/m/A/X/1.flac", "/m/A/Y/1.flac" }
         from album in new[] { "X", "x" }
         from year in new int?[] { null, 0, 1999, 2000 }
         select new Template(path, album, "A", year)).ToList();

    private static void AssertPartition(AlbumTrackRow[] rows, List<AlbumSummaryDto> cards, string label)
    {
        var listed = cards.SelectMany(c => c.TrackIds).ToList();
        Assert.True(listed.Order().SequenceEqual(rows.Select(r => r.Id).Order()),
            $"{label}: every row is in exactly one card ([{string.Join(",", rows.Select(r => r.Id))}] vs [{string.Join(",", listed)}])");
        foreach (var card in cards)
        {
            var members = rows.Where(r => card.TrackIds.Contains(r.Id)).ToList();
            Assert.Equal(card.TrackIds.Count, card.TrackCount);
            Assert.Equal(members.Sum(r => r.DurationSeconds ?? 0), card.DurationSeconds);
            Assert.Equal(members.Sum(r => r.FileSizeBytes), card.ByteSize);
            Assert.Equal(members.Sum(r => r.PlayCount), card.PlayCount);
            Assert.Equal(card.Key, card.FolderKeys[0]);
            if (card.CoverSongId is { } cover)
                Assert.Contains(cover, card.TrackIds);
            Assert.Equal(members.Any(r => r.HasCoverArt), card.CoverSongId is not null);
        }
    }

    [Fact]
    public void Every_row_lands_in_exactly_one_card_and_the_totals_are_conserved()
    {
        var libraries = 0;
        foreach (var rows in Libraries(StructureDomain, InvariantKit.Deep ? 3 : 2))
        {
            libraries++;
            var unmerged = AlbumProjection.Build(rows, merge: false);
            var merged = AlbumProjection.Build(rows, merge: true);
            AssertPartition(rows, unmerged, "unmerged");
            AssertPartition(rows, merged, "merged");

            Assert.Equal(unmerged.Count, unmerged.Select(c => c.Key).Distinct(StringComparer.Ordinal).Count());
            var folderKeys = merged.SelectMany(c => c.FolderKeys).ToList();
            Assert.Equal(folderKeys.Count, folderKeys.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(unmerged.Select(c => c.Key).Order(StringComparer.Ordinal), folderKeys.Order(StringComparer.Ordinal));
            Assert.Equal(merged.Count, merged.Select(c => $"{c.Artist.ToLowerInvariant()}::{c.Title.ToLowerInvariant()}").Distinct(StringComparer.Ordinal).Count());
        }
        Assert.Equal(1 + 45 + (45 * 45) + (InvariantKit.Deep ? 45 * 45 * 45 : 0), libraries);
    }

    [Fact]
    public void A_card_year_is_the_earliest_positive_year_of_its_tracks()
    {
        foreach (var rows in Libraries(YearDomain, InvariantKit.Deep ? 3 : 2))
            foreach (var merge in new[] { false, true })
                foreach (var card in AlbumProjection.Build(rows, merge))
                {
                    var positive = rows.Where(r => card.TrackIds.Contains(r.Id) && r.Year is > 0).Select(r => r.Year!.Value).ToList();
                    if (positive.Count > 0)
                        Assert.Equal(positive.Min(), card.Year);
                    else
                        Assert.True(card.Year is null or 0, $"a card with no positive year shows {card.Year}");
                }
    }

    [Fact]
    public void The_projection_and_its_endpoint_never_reference_the_pipeline_album_key()
    {
        foreach (var type in new[] { typeof(AlbumProjection), typeof(AlbumsEndpoints) })
        {
            var references = InvariantKit.ReferencedMembers(type);
            Assert.NotEmpty(references);
            var offending = references.Where(r => InvariantKit.DeclaringTypeOf(r.Target) == typeof(AlbumGroupKey)).ToList();
            Assert.True(offending.Count == 0,
                $"{type.Name} reaches AlbumGroupKey: {string.Join(", ", offending.Select(o => $"{o.Site.Name} -> {o.Target.Name}"))}");
        }
    }
}
