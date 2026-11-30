using System.Reflection;
using System.Text.Json;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;
using static MusicHoarder.Api.Tests.Artists.ArtistTestKit;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// <see cref="DetectionCountMemo"/> is sound only while each detector's <c>StampOf</c> covers exactly
/// what its static <c>Detect</c> is given: equal stamps must mean equal detections, and any change to
/// a Detect argument must move the stamp.
/// </summary>
public class DetectionStampInvariantTests
{
    private static readonly Guid OwnerA = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid OwnerB = new("bbbbbbbb-0000-0000-0000-000000000002");

    private static string Hex(byte[] stamp) => Convert.ToHexString(stamp);

    [Fact]
    public void Each_stamp_takes_exactly_the_parameters_of_its_detection()
    {
        foreach (var detector in new[] { typeof(AlbumDuplicateDetector), typeof(ArtistDuplicateService) })
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            var detect = detector.GetMethod("Detect", flags)!;
            var stamp = detector.GetMethod("StampOf", flags)!;
            Assert.Equal(
                detect.GetParameters().Select(p => (p.ParameterType, p.Name)),
                stamp.GetParameters().Select(p => (p.ParameterType, p.Name)));
        }
    }

    [Fact]
    public void The_album_stamp_is_injective_over_every_library_of_up_to_two_songs()
    {
        var domain = (from owner in new[] { OwnerA, OwnerB }
                      from album in new[] { null, "", "a" }
                      from albumArtist in new[] { null, "", "a" }
                      from artist in new[] { null, "a" }
                      from compilation in new[] { false, true }
                      select (owner, album, albumArtist, artist, compilation)).ToList();
        var seen = new Dictionary<string, string>();
        foreach (var library in InvariantKit.Sequences(domain, 2))
        {
            var songs = library.Select(c => new SongMetadata
            { SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default,
                OwnerUserId = c.owner, Album = c.album, AlbumArtist = c.albumArtist, Artist = c.artist, IsCompilation = c.compilation,
            }).ToList();
            var description = string.Join(" | ", library);
            var stamp = Hex(AlbumDuplicateDetector.StampOf(songs, [], 90));
            Assert.True(seen.TryAdd(stamp, description), $"[{description}] and [{seen.GetValueOrDefault(stamp)}] share a stamp");
        }
        Assert.Equal(1 + 72 + (72 * 72), seen.Count);
    }

    [Fact]
    public void The_artist_stamp_is_injective_over_songs_dismissals_and_settings()
    {
        var songDomain = (from artist in new[] { null, "", "a" }
                          from albumArtist in new[] { null, "", "a" }
                          from artists in new[] { null, "a;b" }
                          from mbids in new[] { null, "m" }
                          from albumArtistMbid in new[] { null, "m" }
                          select (artist, albumArtist, artists, mbids, albumArtistMbid)).ToList();
        (string, string)[] pairs = [("a", "b"), ("a", "bc"), ("ab", "c")];
        var seen = new HashSet<string>();
        var inputs = 0;
        foreach (var library in InvariantKit.Sequences(songDomain, 1))
        foreach (var dismissed in InvariantKit.Subsets(pairs))
        foreach (var (threshold, floor, block) in new[] { (92.0, 70.0, 50), (70.0, 92.0, 50), (92.0, 70.0, 51), (-0.0, 0.0, 50), (0.0, -0.0, 50) })
        {
            inputs++;
            var songs = library.Select(c => new SongMetadata
            { SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default,
                Artist = c.artist, AlbumArtist = c.albumArtist, Artists = c.artists,
                ArtistMusicBrainzIds = c.mbids, AlbumArtistMusicBrainzId = c.albumArtistMbid,
            }).ToList();
            Assert.True(seen.Add(Hex(ArtistDuplicateService.StampOf(songs, dismissed.ToHashSet(), threshold, floor, block))),
                $"two different inputs share a stamp: [{string.Join(" | ", library)}] {string.Join(",", dismissed)} {threshold}/{floor}/{block}");
        }
        Assert.Equal(inputs, seen.Count);
    }

    private static readonly string[] Albums = ["The Blueprint 3", "Blueprint 3", "Songs of Love & Hate", "Songs of Love and Hate", "Graduation", "Graduation (Deluxe)"];
    private static readonly string?[] ArtistNames = [null, "Jay-Z", "JAY Z", "Jay Z", "Kanye West", "Kanye West feat. Jay-Z", "Kanye  West", "Various Artists"];

    private static List<SongMetadata> RandomLibrary(Random random, int size) => Enumerable.Range(0, size).Select(_ => new SongMetadata
    { SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default,
        OwnerUserId = OwnerA,
        Album = Albums[random.Next(Albums.Length)],
        AlbumArtist = ArtistNames[random.Next(ArtistNames.Length)],
        Artist = ArtistNames[random.Next(1, ArtistNames.Length)],
        Artists = random.Next(3) == 0 ? "Kanye West;Jay-Z" : null,
        ArtistMusicBrainzIds = random.Next(3) == 0 ? "mbid-kanye" : null,
        AlbumArtistMusicBrainzId = random.Next(3) == 0 ? "mbid-jay" : null,
        IsCompilation = random.Next(5) == 0,
    }).ToList();

    private static string Json(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public void Equal_stamps_give_equal_detections_whatever_else_the_rows_carry()
    {
        using var db = NewContext();
        var options = new MusicEnricherOptions();
        var random = new Random(20261130);
        var albumDismissals = new[] { ("artist", "blueprint 3", "the blueprint 3"), ("x", "a", "b") };
        var artistDismissals = new[] { ("jay z", "jayz"), ("kanye west", "kanye west jay z") };

        for (var run = 0; run < (InvariantKit.Deep ? 3000 : 100); run++)
        {
            var original = RandomLibrary(random, random.Next(1, 9));
            var noisy = original.Select((s, i) =>
            {
                var copy = AlbumDuplicateDetector.DetectColumns.Copy(s);
                foreach (var name in ArtistDuplicateService.DetectColumns.Names)
                    typeof(SongMetadata).GetProperty(name)!.SetValue(copy, typeof(SongMetadata).GetProperty(name)!.GetValue(s));
                return copy.FillExcept(db, seed: run * 31 + i, AlbumDuplicateDetector.DetectColumns.Names, ArtistDuplicateService.DetectColumns.Names);
            }).ToList();

            var albumSetA = albumDismissals.Take(run % 3).ToHashSet();
            var albumSetB = albumDismissals.Take(run % 3).Reverse().ToHashSet();
            Assert.Equal(
                Hex(AlbumDuplicateDetector.StampOf(original, albumSetA, options.AlbumMergeFuzzyThreshold)),
                Hex(AlbumDuplicateDetector.StampOf(noisy, albumSetB, options.AlbumMergeFuzzyThreshold)));
            Assert.Equal(
                Json(AlbumDuplicateDetector.Detect(original, albumSetA, options.AlbumMergeFuzzyThreshold)),
                Json(AlbumDuplicateDetector.Detect(noisy, albumSetB, options.AlbumMergeFuzzyThreshold)));

            var artistSetA = artistDismissals.Take(run % 3).ToHashSet();
            var artistSetB = artistDismissals.Take(run % 3).Reverse().ToHashSet();
            var settings = (options.ArtistMergeFuzzyThreshold, options.ArtistMergeIdentityFuzzyThreshold, options.DuplicateMaxBlockSize);
            Assert.Equal(
                Hex(ArtistDuplicateService.StampOf(original, artistSetA, settings.Item1, settings.Item2, settings.Item3)),
                Hex(ArtistDuplicateService.StampOf(noisy, artistSetB, settings.Item1, settings.Item2, settings.Item3)));
            Assert.Equal(
                Json(ArtistDuplicateService.Detect(original, artistSetA, settings.Item1, settings.Item2, settings.Item3)),
                Json(ArtistDuplicateService.Detect(noisy, artistSetB, settings.Item1, settings.Item2, settings.Item3)));
        }
    }

    [Fact]
    public void Changing_any_detection_input_moves_the_stamp()
    {
        var random = new Random(7);
        var library = RandomLibrary(random, 4);
        var albumBase = Hex(AlbumDuplicateDetector.StampOf(library, [], 90));
        var artistBase = Hex(ArtistDuplicateService.StampOf(library, [], 92, 70, 50));

        foreach (var (columns, stampOf, baseline) in new (SongColumnSet, Func<List<SongMetadata>, string>, string)[]
                 {
                     (AlbumDuplicateDetector.DetectColumns, songs => Hex(AlbumDuplicateDetector.StampOf(songs, [], 90)), albumBase),
                     (ArtistDuplicateService.DetectColumns, songs => Hex(ArtistDuplicateService.StampOf(songs, [], 92, 70, 50)), artistBase),
                 })
        {
            foreach (var name in columns.Names)
            {
                var property = typeof(SongMetadata).GetProperty(name)!;
                for (var i = 0; i < library.Count; i++)
                {
                    var changed = library.Select(s => columns.Copy(s)).ToList();
                    var current = property.GetValue(changed[i]);
                    object? other = property.PropertyType == typeof(bool) ? !(bool)current!
                        : property.PropertyType == typeof(Guid) ? Guid.NewGuid()
                        : current is null ? "" : null;
                    property.SetValue(changed[i], other);
                    Assert.True(stampOf(changed) != baseline, $"changing {name} of song {i} left the stamp unchanged");
                }
            }
            Assert.True(stampOf([.. library.Take(3)]) != baseline, "dropping a song left the stamp unchanged");
        }

        Assert.NotEqual(albumBase, Hex(AlbumDuplicateDetector.StampOf(library, [("s", "a", "b")], 90)));
        Assert.NotEqual(albumBase, Hex(AlbumDuplicateDetector.StampOf(library, [], 90.5)));
        Assert.NotEqual(artistBase, Hex(ArtistDuplicateService.StampOf(library, [("a", "b")], 92, 70, 50)));
        Assert.NotEqual(artistBase, Hex(ArtistDuplicateService.StampOf(library, [], 92.5, 70, 50)));
        Assert.NotEqual(artistBase, Hex(ArtistDuplicateService.StampOf(library, [], 92, 70.5, 50)));
        Assert.NotEqual(artistBase, Hex(ArtistDuplicateService.StampOf(library, [], 92, 70, 51)));
    }
}
