using System.Reflection;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// <see cref="AlbumIdentityReconciler.Reconcile"/> elects one identity per album from its full
/// membership. The election splits into independent field families: the release-anchored family
/// (release id, disc and track numbers, album, year — AlbumIdentityReconciler.cs:31-45, 52-58) reads
/// nothing else, and the album-artist family (album artist and its MBID, :38-39, :90-107) reads
/// nothing else, so each family is enumerated on its own with the other family left blank.
/// </summary>
public class AlbumIdentityInvariantTests
{
    private static readonly AlbumIdentityReconciler Reconciler = new();

    private sealed record ReleaseFacts(string? ReleaseId, int? Disc, int? Track, string? Album, int? Year);

    private sealed record ArtistFacts(string? AlbumArtist, string? Mbid);

    private static readonly List<ReleaseFacts> ReleaseDomain =
        (from id in new[] { null, "A", " A", "B" }
         from anchor in new (int?, int?)[] { (1, 1), (1, 2), (null, null) }
         from album in new[] { null, "X", "x" }
         from year in new int?[] { null, 2000, 2001 }
         select new ReleaseFacts(id, anchor.Item1, anchor.Item2, album, year)).ToList();

    private static readonly List<ArtistFacts> ArtistDomain =
        (from artist in new[] { null, "P", "p", " P", "Q" }
         from mbid in new[] { null, "m1", "m2" }
         select new ArtistFacts(artist, mbid)).ToList();

    private static SongMetadata Song(ReleaseFacts f) => new()
    {
        SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default,
        MusicBrainzReleaseId = f.ReleaseId, DiscNumber = f.Disc, TrackNumber = f.Track, Album = f.Album, Year = f.Year,
        ReleaseTypePrimary = f.Album, MusicBrainzReleaseGroupId = f.ReleaseId,
    };

    private static SongMetadata Song(ArtistFacts f) => new() { SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default, AlbumArtist = f.AlbumArtist, AlbumArtistMusicBrainzId = f.Mbid };

    private static SongMetadata WithIdentity(SongMetadata source, AlbumIdentity identity) => new()
    {
        SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default,
        DiscNumber = source.DiscNumber,
        TrackNumber = source.TrackNumber,
        Album = identity.Album,
        AlbumArtist = identity.AlbumArtist,
        Year = identity.Year,
        IsCompilation = identity.IsCompilation,
        TotalDiscs = identity.TotalDiscs,
        ReleaseTypePrimary = identity.ReleaseTypePrimary,
        ReleaseTypes = identity.ReleaseTypes,
        MusicBrainzReleaseId = identity.MusicBrainzReleaseId,
        MusicBrainzReleaseGroupId = identity.MusicBrainzReleaseGroupId,
        AlbumArtistMusicBrainzId = identity.AlbumArtistMusicBrainzId,
    };

    private static void AssertOrderFreeAndStable<T>(IReadOnlyList<T> domain, int size, Func<T, SongMetadata> song, string family)
    {
        var multisets = 0;
        foreach (var multiset in InvariantKit.Multisets(domain, size))
        {
            multisets++;
            var members = multiset.Select(song).ToList();
            var elected = Reconciler.Reconcile(members);
            foreach (var permutation in InvariantKit.Permutations(members))
                Assert.True(elected == Reconciler.Reconcile(permutation),
                    $"{family}: reordering [{string.Join("; ", multiset)}] elected a different identity");

            var healed = members.Select(m => WithIdentity(m, elected)).ToList();
            Assert.True(elected == Reconciler.Reconcile(healed),
                $"{family}: rows already carrying the elected identity of [{string.Join("; ", multiset)}] elect something else");
        }
        Assert.True(multisets > 0);
    }

    [Fact]
    public void Release_family_is_order_free_and_a_fixpoint_for_up_to_three_members()
    {
        for (var size = 1; size <= (InvariantKit.Deep ? 3 : 2); size++)
            AssertOrderFreeAndStable(ReleaseDomain, size, Song, "release family");
    }

    [Fact]
    public void Artist_family_is_order_free_and_a_fixpoint_for_up_to_four_members()
    {
        for (var size = 1; size <= (InvariantKit.Deep ? 4 : 3); size++)
            AssertOrderFreeAndStable(ArtistDomain, size, Song, "album-artist family");
    }

    [Fact]
    public void Compilation_and_disc_count_are_order_free_for_up_to_four_members()
    {
        var domain = (from c in new[] { false, true } from d in new int?[] { null, 0, 1, 2 } select (c, d)).ToList();
        AssertOrderFreeAndStable(domain, 4, f => new SongMetadata { SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default, IsCompilation = f.c, TotalDiscs = f.d }, "compilation/discs");
    }

    [Fact]
    public void The_anchor_key_orders_tracks_by_disc_then_track_with_missing_numbers_last()
    {
        var anchor = typeof(AlbumIdentityReconciler).GetMethod("AnchorKey", BindingFlags.NonPublic | BindingFlags.Static)!;
        int?[] values = [null, -1, 0, 1, 2, 1000, int.MaxValue - 1];
        long Key(int? disc, int? track) => (long)anchor.Invoke(null, [new SongMetadata { SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default, DiscNumber = disc, TrackNumber = track }])!;
        static long Effective(int? v) => v is > 0 ? v.Value : int.MaxValue;

        foreach (var d1 in values)
            foreach (var t1 in values)
                foreach (var d2 in values)
                    foreach (var t2 in values)
                    {
                        var lexicographic = (Effective(d1), Effective(t1)).CompareTo((Effective(d2), Effective(t2)));
                        Assert.Equal(Math.Sign(lexicographic), Math.Sign(Key(d1, t1).CompareTo(Key(d2, t2))));
                    }
    }
}
