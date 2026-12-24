using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public sealed class SongListOrderingTests
{
    [Fact]
    public void SortInPlace_StandardMode_UsesInvariantCultureAndEveryTieBreaker()
    {
        var rows = new List<SongSortKey>
        {
            new("Zedd", "A", 1, "T", "a.mp3", 10),
            new("Ólafur", "A", 1, "T", "a.mp3", 11),
            new("alice", "A", 1, "T", "a.mp3", 12),
            new(null, "A", 1, "T", "a.mp3", 13),            // null Artist => "" sorts first
            new("Zedd", "B", 1, "T", "a.mp3", 20),          // Album tie-break
            new("Zedd", null, 1, "T", "a.mp3", 21),         // null Album => "" sorts before "A"
            new("Zedd", "A", 2, "T", "a.mp3", 22),          // TrackNumber 2 after 1
            new("Zedd", "A", null, "T", "a.mp3", 23),       // null TrackNumber => 0 sorts before 1
            new("Zedd", "A", 1, "U", "a.mp3", 24),          // Title tie-break ("U" > "T")
            new("Zedd", "A", 1, null, "a.mp3", 25),         // null Title => "" sorts before "T"
            new("Zedd", "A", 1, "T", "b.mp3", 26),          // FileName tie-break ("b.mp3" > "a.mp3")
            new("Zedd", "A", 1, "T", "a.mp3", 9),           // Id tie-break (9 < 10)
        };

        SongListOrdering.SortInPlace(rows, static k => k);

        Assert.Equal([13, 12, 11, 21, 23, 25, 9, 10, 26, 24, 22, 20], rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public void SortInPlace_StandardMode_IgnoresDiscNumber()
    {
        var rows = new List<SongSortKey>
        {
            new("Artist", "Album", 2, "Track 2", "02.mp3", 1, DiscNumber: 1),
            new("Artist", "Album", 1, "Track 1", "01.mp3", 2, DiscNumber: 2),
        };

        SongListOrdering.SortInPlace(rows, static k => k, includeDisc: false);

        // TrackNumber 1 (Disc 2) sorts before TrackNumber 2 (Disc 1) when includeDisc is false.
        Assert.Equal([2, 1], rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public void SortInPlace_DiscAwareMode_OrdersByDiscNumberDefaultingNullToOne()
    {
        var rows = new List<SongSortKey>
        {
            new("Artist", "Album", 1, "Disc 2 Track 1", "d2t1.mp3", 1, DiscNumber: 2),
            new("Artist", "Album", 2, "Null Disc Track 2", "t2.mp3", 2, DiscNumber: null),
            new("Artist", "Album", 1, "Disc 1 Track 1", "d1t1.mp3", 3, DiscNumber: 1),
            new("Artist", "Album", 3, "Disc 1 Track 3", "d1t3.mp3", 4, DiscNumber: 1),
            new("Artist", "Album", 1, "Null Disc Track 1", "t1.mp3", 5, DiscNumber: null),
            new("Artist", "Album", 5, "Disc 0 Track 5", "d0t5.mp3", 6, DiscNumber: 0),
        };

        SongListOrdering.SortInPlace(rows, static k => k, includeDisc: true);

        // Disc 0 first, then Disc 1 and null (both treated as 1) ordered by TrackNumber then Title, then Disc 2.
        Assert.Equal([6, 3, 5, 2, 4, 1], rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public void Compare_UsesInvariantCultureForAllStringKeys()
    {
        // Artist: lowercase before uppercase of next letter, diacritic folded near base letter.
        Assert.True(SongListOrdering.Compare(
            new SongSortKey("alice", "A", 1, "T", "a.mp3", 1),
            new SongSortKey("Beta", "A", 1, "T", "a.mp3", 2)) < 0);
        Assert.True(SongListOrdering.Compare(
            new SongSortKey("Ólafur", "A", 1, "T", "a.mp3", 1),
            new SongSortKey("Zedd", "A", 1, "T", "a.mp3", 2)) < 0);

        // Album, Title, FileName all use StringComparer.InvariantCulture too.
        Assert.True(SongListOrdering.Compare(
            new SongSortKey("A", "álbum", 1, "T", "a.mp3", 1),
            new SongSortKey("A", "Beta", 1, "T", "a.mp3", 2)) < 0);
        Assert.True(SongListOrdering.Compare(
            new SongSortKey("A", "A", 1, "éclair", "a.mp3", 1),
            new SongSortKey("A", "A", 1, "Fable", "a.mp3", 2)) < 0);
        Assert.True(SongListOrdering.Compare(
            new SongSortKey("A", "A", 1, "T", "a.mp3", 1),
            new SongSortKey("A", "A", 1, "T", "B.mp3", 2)) < 0);
    }
}
