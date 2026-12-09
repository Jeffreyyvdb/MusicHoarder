using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.History;

namespace MusicHoarder.Api.Tests.History;

/// <summary>
/// <see cref="ActivityFeedPage"/> on plain lists, with no sources and no database. The endpoint-level
/// pins in <c>HistoryFeedBehaviourTests</c> cover the same rules end to end; these cover the merge of
/// several sources' lists and the parsers on their own.
/// </summary>
public class ActivityFeedPageTests
{
    private static readonly DateTime Now = new(2026, 9, 14, 12, 0, 0, DateTimeKind.Utc);

    private static HistorySummary Entry(string id, DateTime at, string category = ActivityCategory.Lyrics)
        => new(id, "kind", category, id, null, ActivityTint.Ok, "Artist", "Album", null, null, 1, at, null, []);

    private static HistoryFeedResponse Build(
        IEnumerable<IReadOnlyList<HistorySummary>> perSource, HashSet<string>? wanted = null,
        DateTime? cursorAt = null, string cursorId = "", int pageSize = 50)
        => ActivityFeedPage.Build(perSource, artist: null, album: null, problems: null, wanted, cursorAt, cursorId, pageSize);

    [Fact]
    public void SeveralSourcesLists_MergeIntoOneOrderedFeed()
    {
        var feed = Build(
        [
            [Entry("l1", Now.AddMinutes(-2)), Entry("l2", Now)],
            [],
            [Entry("w1", Now.AddMinutes(-1), ActivityCategory.Written)],
        ]);

        Assert.Equal(["l2", "w1", "l1"], feed.Summaries.Select(s => s.Id));
        Assert.Equal(3, feed.TotalEventsInWindow);
        Assert.Equal(2, feed.CategoryCounts[ActivityCategory.Lyrics]);
        Assert.Equal(1, feed.CategoryCounts[ActivityCategory.Written]);
        Assert.Null(feed.NextCursor);
    }

    [Fact]
    public void NothingCollected_IsAnEmptyLastPage()
    {
        var feed = Build([[], []]);

        Assert.Empty(feed.Summaries);
        Assert.Empty(feed.CategoryCounts);
        Assert.Equal(0, feed.TotalEventsInWindow);
        Assert.Null(feed.NextCursor);
    }

    [Fact]
    public void AFullPageWithNothingAfterIt_HasNoCursor()
    {
        var feed = Build([[Entry("a", Now), Entry("b", Now)]], pageSize: 2);

        Assert.Equal(2, feed.Summaries.Count);
        Assert.Null(feed.NextCursor);
    }

    [Fact]
    public void ACursorWrittenByOnePage_ParsesBackToTheSamePlace()
    {
        var first = Build([[Entry("a", Now), Entry("b", Now), Entry("c", Now)]], pageSize: 1);
        var (at, id) = ActivityFeedPage.ParseCursor(first.NextCursor);

        Assert.Equal(Now, at);
        Assert.Equal(DateTimeKind.Utc, at!.Value.Kind);
        Assert.Equal("a", id);
        var second = Build([[Entry("a", Now), Entry("b", Now), Entry("c", Now)]], cursorAt: at, cursorId: id, pageSize: 1);
        Assert.Equal("b", Assert.Single(second.Summaries).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    [InlineData("garbage|id")]
    public void AMissingOrUnreadableCursor_MeansTheFirstPage(string? raw)
        => Assert.Equal((null, ""), ActivityFeedPage.ParseCursor(raw));

    [Fact]
    public void ACursorKeepsEverythingAfterTheFirstPipeAsTheId()
        => Assert.Equal("cover|/dest/A|x|", ActivityFeedPage.ParseCursor("2026-09-14T12:00:00.0000000Z|cover|/dest/A|x|").Id);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ,")]
    [InlineData("bogus,nope")]
    public void NoKnownCategory_MeansEverything(string? raw)
        => Assert.Null(ActivityFeedPage.ParseCategories(raw));

    [Fact]
    public void Categories_AreTrimmedLowercasedAndLimitedToKnownOnes()
        => Assert.Equal(
            [ActivityCategory.Artwork, ActivityCategory.Lyrics],
            ActivityFeedPage.ParseCategories(" Lyrics,ARTWORK , bogus,lyrics")!.Order());
}
