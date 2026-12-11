using MusicHoarder.Api.History;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.History;

/// <summary>
/// <see cref="LibraryWriteRollUp.RollUp"/> on hand-built events, with no database. The feed-level
/// rules (headlines, ids, the window and owner the log is read for) are pinned through the endpoint
/// in <c>HistoryFeedBehaviourTests</c>; these cover what only the roll-up itself can show.
/// </summary>
public class LibraryWriteRollUpTests
{
    private static readonly DateTime Now = new(2026, 9, 14, 12, 0, 0, DateTimeKind.Utc);

    private static LibraryWriteEvent Track(string field, DateTime at, string folder = "/dest/A/Album", int songId = 1)
        => new()
        {
            Kind = LibraryWriteEventKind.TrackTagsWritten, SongId = songId, FieldName = field,
            OldValue = "old", NewValue = "new", WrittenAtUtc = at,
            AlbumFolder = folder, Album = "Album", AlbumArtist = "A",
        };

    [Fact]
    public void NoEvents_RollUpToNothing()
        => Assert.Empty(LibraryWriteRollUp.RollUp([], new Dictionary<int, string?>()));

    [Fact]
    public void Summaries_ComeBackNewestFirst_WhateverOrderTheEventsArriveIn()
    {
        LibraryWriteEvent[] events =
        [
            Track("Genre", Now.AddHours(-2), folder: "/dest/A/Old"),
            Track("Genre", Now, folder: "/dest/A/New"),
            Track("Year", Now.AddHours(-1), folder: "/dest/A/Old"),
        ];

        var summaries = LibraryWriteRollUp.RollUp(events, new Dictionary<int, string?>());

        Assert.Equal(
            [("tags", Now), ("year-correction", Now.AddHours(-1)), ("tags", Now.AddHours(-2))],
            summaries.Select(s => (s.Kind, s.LatestWrittenAtUtc)));
    }

    [Theory]
    [InlineData("Album", "consolidation")]
    [InlineData("MusicBrainzReleaseId", "consolidation")]
    [InlineData("MusicBrainzReleaseGroupId", "consolidation")]
    [InlineData("Artist", "artist-rename")]
    [InlineData("AlbumArtist", "artist-rename")]
    [InlineData("AlbumArtistMusicBrainzId", "artist-rename")]
    [InlineData("Year", "year-correction")]
    [InlineData("Title", "tags")]
    [InlineData("TrackNumber", "tags")]
    public void EachTagField_LandsInItsEntryKind(string field, string kind)
    {
        var summary = Assert.Single(LibraryWriteRollUp.RollUp([Track(field, Now)], new Dictionary<int, string?>()));
        Assert.Equal(kind, summary.Kind);
    }

    [Fact]
    public void AFieldlessTrackWrite_IsATagRewriteWithAnEmptyFieldName()
    {
        var summary = Assert.Single(LibraryWriteRollUp.RollUp(
            [Track(null!, Now)], new Dictionary<int, string?> { [1] = "Song" }));

        Assert.Equal("tags", summary.Kind);
        var change = Assert.Single(summary.Changes);
        Assert.Equal("", change.Field);
        Assert.Equal("Song", change.TrackTitle);
    }
}
