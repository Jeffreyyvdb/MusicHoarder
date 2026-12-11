using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.History;
using MusicHoarder.Api.History.Sources;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Pins what <c>GET /api/history</c> returns for destination writes (the headline, id, tint and
/// change list of each rolled-up entry, and the window and owner the write log is read for) and how
/// the feed filters, counts and pages whatever its sources hand it. Every test goes through
/// <see cref="HistoryEndpoints.GetHistory(MusicHoarderDbContext, IEnumerable{IActivitySource}, DateTime?, DateTime?, string?, string?, string?, bool?, string?, int?, CancellationToken)"/>,
/// so it holds however that work is split up behind the endpoint.
/// </summary>
public class HistoryFeedBehaviourTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly Guid OtherOwner = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Now = new(2026, 9, 14, 12, 0, 0, DateTimeKind.Utc);

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;

    private static HistoryFeedResponse Value(IResult result)
        => (HistoryFeedResponse)((IValueHttpResult)result).Value!;

    private static async Task<HistoryFeedResponse> Feed(
        MusicHoarderDbContext db, IEnumerable<IActivitySource>? sources = null,
        DateTime? from = null, DateTime? to = null, string? artist = null, string? album = null,
        string? category = null, bool? problems = null, string? cursor = null, int? take = null)
        => Value(await HistoryEndpoints.GetHistory(
            db, sources ?? [new LibraryWriteActivitySource(db)],
            from ?? Now.AddDays(-1), to ?? Now.AddDays(1), artist, album, category, problems, cursor, take, ct: default));

    private static SongMetadata AddSong(MusicHoarderDbContext db, string title, Guid? owner = null)
    {
        var song = new SongMetadata
        {
            OwnerUserId = owner ?? Owner,
            SourcePath = $"/src/{Guid.NewGuid():N}.mp3",
            FileName = "x.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1000,
            LastModifiedUtc = Now,
            IndexedAtUtc = Now,
            Title = title,
            Artist = "Artist",
        };
        db.Songs.Add(song);
        db.SaveChanges();
        return song;
    }

    private static LibraryWriteEvent AddEvent(
        MusicHoarderDbContext db, int? songId, string? field, string? oldValue, string? newValue, DateTime at,
        LibraryWriteEventKind kind = LibraryWriteEventKind.TrackTagsWritten, string folder = "/dest/Artist/Album",
        string album = "Album", string albumArtist = "Artist", bool isAlbumIdentity = false, Guid? runId = null,
        Guid? owner = null)
    {
        var e = new LibraryWriteEvent
        {
            OwnerUserId = owner ?? Owner,
            SongId = songId,
            Kind = kind,
            WrittenAtUtc = at,
            AlbumFolder = folder,
            Album = album,
            AlbumArtist = albumArtist,
            FieldName = field,
            OldValue = oldValue,
            NewValue = newValue,
            IsAlbumIdentityField = isAlbumIdentity,
            RunId = runId,
        };
        db.LibraryWriteEvents.Add(e);
        db.SaveChanges();
        return e;
    }

    // ---- The destination-write roll-up ----

    [Fact]
    public async Task YearCorrection_SaysOldToNew_AndYearSet_WhenThereWasNoYear()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var s1 = AddSong(db, "T1");
        var s2 = AddSong(db, "T2");
        AddEvent(db, s1.Id, "Year", "2019", "2020", Now);
        AddEvent(db, s2.Id, "Year", null, "2020", Now, folder: "/dest/Artist/Other", album: "Other");

        var feed = await Feed(db);

        var corrected = Assert.Single(feed.Summaries, s => s.Album == "Album");
        Assert.Equal("year-correction", corrected.Kind);
        Assert.Equal("Year corrected 2019 → 2020 for 'Album'", corrected.Headline);
        var set = Assert.Single(feed.Summaries, s => s.Album == "Other");
        Assert.Equal("Year set to 2020 for 'Other'", set.Headline);
    }

    [Fact]
    public async Task ArtistFields_RollIntoArtistEntries_AndASetArtistReadsAsSet()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var s1 = AddSong(db, "T1");
        var s2 = AddSong(db, "T2");
        AddEvent(db, s1.Id, "AlbumArtist", null, "Ye", Now);
        AddEvent(db, s2.Id, "AlbumArtistMusicBrainzId", null, "Ye", Now);

        var summary = Assert.Single((await Feed(db)).Summaries);

        Assert.Equal("artist-rename", summary.Kind);
        Assert.Equal("Artist set to 'Ye' on 2 tracks", summary.Headline);
        Assert.Equal(2, summary.TrackCount);
    }

    [Fact]
    public async Task ReleaseGroupChange_IsAConsolidation_AndOneReleaseLeavesTheCountOut()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var s1 = AddSong(db, "T1");
        var s2 = AddSong(db, "T2");
        AddEvent(db, s1.Id, "MusicBrainzReleaseGroupId", "rg-a", "rg-b", Now, isAlbumIdentity: true);
        AddEvent(db, s2.Id, "MusicBrainzReleaseId", "rel-a", "rel-b", Now, isAlbumIdentity: true);
        AddEvent(db, s2.Id, "Album", "Old", "Album", Now, isAlbumIdentity: true);

        var summary = Assert.Single((await Feed(db)).Summaries);

        Assert.Equal("consolidation", summary.Kind);
        Assert.Equal("Album 'Album' consolidated across 2 tracks", summary.Headline);
        Assert.Equal(3, summary.Changes.Count);
    }

    [Fact]
    public async Task TagRewrite_CountsDistinctTracks_AndCarriesTheFeedFields()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var song = AddSong(db, "Song Title");
        var firstRun = Guid.NewGuid();
        var secondRun = Guid.NewGuid();
        AddEvent(db, song.Id, "Genre", "Pop", "Rock", Now.AddMinutes(-5), runId: firstRun);
        AddEvent(db, song.Id, "Title", "Old", "Song Title", Now, runId: secondRun);
        AddEvent(db, 999_999, "Comment", null, "x", Now.AddMinutes(-10), runId: Guid.NewGuid());

        var summary = Assert.Single((await Feed(db)).Summaries);

        Assert.Equal("tags", summary.Kind);
        Assert.Equal(ActivityCategory.Written, summary.Category);
        Assert.Equal(ActivityTint.Ok, summary.Tint);
        Assert.Equal("Tags updated on 2 tracks of 'Album'", summary.Headline);
        Assert.Equal("tags|/dest/Artist/Album|Tags updated on 2 tracks of 'Album'|", summary.Id);
        Assert.Null(summary.Detail);
        Assert.Null(summary.SongId);
        Assert.Null(summary.TrackTitle);
        Assert.Equal("Artist", summary.AlbumArtist);
        Assert.Equal("Album", summary.Album);
        Assert.Equal(2, summary.TrackCount);
        Assert.Equal(Now, summary.LatestWrittenAtUtc);
        // The run id is the first event's in load order, which is newest first.
        Assert.Equal(secondRun, summary.RunId);

        // Changes newest first, each titled from the song when the song still exists.
        Assert.Equal(["Title", "Genre", "Comment"], summary.Changes.Select(c => c.Field));
        Assert.Equal(["Song Title", "Song Title", null], summary.Changes.Select(c => c.TrackTitle));
        var latest = summary.Changes[0];
        Assert.Equal(song.Id, latest.SongId);
        Assert.Equal("Old", latest.OldValue);
        Assert.Equal("Song Title", latest.NewValue);
        Assert.False(latest.IsAlbumIdentity);
        Assert.Equal(Now, latest.WrittenAtUtc);
        Assert.Null(latest.Detail);
    }

    [Fact]
    public async Task TrackWritesInTwoFolders_RollUpPerFolder()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var song = AddSong(db, "T");
        AddEvent(db, song.Id, "Genre", "a", "b", Now, folder: "/dest/Artist/2020 - Album");
        AddEvent(db, song.Id, "Genre", "a", "b", Now, folder: "/dest/Artist/2021 - Album");

        var feed = await Feed(db);

        Assert.Equal(
            ["tags|/dest/Artist/2020 - Album|Tags updated on 1 track of 'Album'|",
             "tags|/dest/Artist/2021 - Album|Tags updated on 1 track of 'Album'|"],
            feed.Summaries.Select(s => s.Id));
    }

    [Theory]
    [InlineData("fetched:spotify", "Fetched from spotify")]
    [InlineData("written", "From the source folder's own artwork")]
    [InlineData("something-else", null)]
    [InlineData("", null)]
    public async Task CoverWrite_IsOneArtworkEntryPerFolder_DescribedByItsSource(string newValue, string? detail)
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var song = AddSong(db, "T");
        var run = Guid.NewGuid();
        AddEvent(db, null, "Cover", null, "written", Now.AddHours(-1), kind: LibraryWriteEventKind.AlbumCoverWritten);
        AddEvent(db, song.Id, "Cover", null, newValue, Now, kind: LibraryWriteEventKind.AlbumCoverWritten, runId: run);

        var summary = Assert.Single((await Feed(db)).Summaries);

        Assert.Equal("cover", summary.Kind);
        Assert.Equal(ActivityCategory.Artwork, summary.Category);
        Assert.Equal(ActivityTint.Info, summary.Tint);
        Assert.Equal("cover|/dest/Artist/Album||", summary.Id);
        Assert.Equal("Cover art added for 'Album'", summary.Headline);
        Assert.Equal(detail, summary.Detail);
        Assert.Equal(song.Id, summary.SongId);
        Assert.Equal(1, summary.TrackCount);
        Assert.Equal(Now, summary.LatestWrittenAtUtc);
        Assert.Equal(run, summary.RunId);
        var change = Assert.Single(summary.Changes);
        Assert.Equal("T", change.TrackTitle);
        Assert.Equal("Cover", change.Field);
    }

    [Fact]
    public async Task WriteLog_IsReadForTheWholeWindow_BoundsIncluded()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var song = AddSong(db, "T");
        var from = Now.AddDays(-2);
        AddEvent(db, song.Id, "Genre", "a", "b", from, folder: "/dest/at-from", album: "AtFrom");
        AddEvent(db, song.Id, "Genre", "a", "b", Now, folder: "/dest/at-to", album: "AtTo");
        AddEvent(db, song.Id, "Genre", "a", "b", from.AddTicks(-1), folder: "/dest/before", album: "Before");
        AddEvent(db, song.Id, "Genre", "a", "b", Now.AddTicks(1), folder: "/dest/after", album: "After");

        var feed = await Feed(db, from: from, to: Now);

        Assert.Equal(["AtFrom", "AtTo"], feed.Summaries.Select(s => s.Album).Order());
    }

    [Fact]
    public async Task WriteLog_KeepsOnlyTheNewest5000Events()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var song = AddSong(db, "T");
        for (var i = 0; i < 5001; i++)
        {
            db.LibraryWriteEvents.Add(new LibraryWriteEvent
            {
                OwnerUserId = Owner, SongId = song.Id, Kind = LibraryWriteEventKind.TrackTagsWritten,
                WrittenAtUtc = Now.AddSeconds(-i), AlbumFolder = "/dest/Artist/Album", Album = "Album",
                AlbumArtist = "Artist", FieldName = "Genre", OldValue = "a", NewValue = $"v{i}",
            });
        }
        db.SaveChanges();

        var summary = Assert.Single((await Feed(db)).Summaries);

        Assert.Equal(5000, summary.Changes.Count);
        Assert.DoesNotContain(summary.Changes, c => c.NewValue == "v5000");
    }

    [Fact]
    public async Task WriteLog_LeavesOutOtherOwnersAndTheDemoOwner_AndTheirSongTitles()
    {
        var options = NewOptions();
        int foreignSongId;
        using (var seed = new MusicHoarderDbContext(options))
        {
            var mine = AddSong(seed, "Mine");
            var foreign = AddSong(seed, "Theirs", OtherOwner);
            foreignSongId = foreign.Id;
            AddEvent(seed, mine.Id, "Genre", "a", "b", Now);
            // An event of mine that points at another owner's song must not borrow that song's title.
            AddEvent(seed, foreign.Id, "Genre", "a", "b", Now.AddMinutes(-1));
            AddEvent(seed, foreign.Id, "Genre", "a", "b", Now, folder: "/dest/other", album: "OtherAlbum", owner: OtherOwner);
            AddEvent(seed, null, "Genre", "a", "b", Now, folder: "/dest/demo", album: "DemoAlbum", owner: WellKnownUsers.DemoId);
        }

        using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));
        var summary = Assert.Single((await Feed(db)).Summaries);

        Assert.Equal("Album", summary.Album);
        Assert.Equal(["Mine", null], summary.Changes.Select(c => c.TrackTitle));
        Assert.Equal(foreignSongId, summary.Changes[1].SongId);

        using var demo = new MusicHoarderDbContext(options, new StubCurrentUser(WellKnownUsers.DemoId));
        Assert.Equal("DemoAlbum", Assert.Single((await Feed(demo)).Summaries).Album);
    }

    [Fact]
    public async Task AlbumTimeline_LabelsEachRollUpKind()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var song = AddSong(db, "T");
        song.Album = "Album";
        song.AlbumArtist = "Artist";
        song.DestinationPath = "/dest/Artist/Album/01.mp3";
        db.SaveChanges();
        AddEvent(db, song.Id, "Album", "Old", "Album", Now.AddMinutes(-4), isAlbumIdentity: true);
        AddEvent(db, song.Id, "Artist", "A", "B", Now.AddMinutes(-3));
        AddEvent(db, song.Id, "Year", "1", "2", Now.AddMinutes(-2));
        AddEvent(db, song.Id, "Genre", "a", "b", Now.AddMinutes(-1));
        AddEvent(db, null, "Cover", null, "written", Now, kind: LibraryWriteEventKind.AlbumCoverWritten);

        var result = await AlbumsEndpoints.GetAlbumTimeline("Artist", "Album", db, default);
        var timeline = (AlbumTimelineResponse)((IValueHttpResult)result).Value!;

        var writes = timeline.Events
            .Where(e => e.Key.StartsWith("write:", StringComparison.Ordinal))
            .Select(e => (e.Key, e.TimeUtc, e.Stage, e.Tint, e.Description))
            .ToList();
        Assert.Equal(
            [
                ("write:consolidation|/dest/Artist/Album|Album 'Album' consolidated across 1 track|", Now.AddMinutes(-4), "CONSOLIDATE", "ok", "Album 'Album' consolidated across 1 track"),
                ("write:artist-rename|/dest/Artist/Album|Artist renamed 'A' → 'B' on 1 track|", Now.AddMinutes(-3), "RENAME", "ok", "Artist renamed 'A' → 'B' on 1 track"),
                ("write:year-correction|/dest/Artist/Album|Year corrected 1 → 2 for 'Album'|", Now.AddMinutes(-2), "YEAR FIX", "ok", "Year corrected 1 → 2 for 'Album'"),
                ("write:tags|/dest/Artist/Album|Tags updated on 1 track of 'Album'|", Now.AddMinutes(-1), "WRITE", "ok", "Tags updated on 1 track of 'Album'"),
                ("write:cover|/dest/Artist/Album||", Now, "COVER", "info", "Cover art added for 'Album'"),
            ],
            writes);
    }

    // ---- Filtering, counting and paging the merged feed ----

    private static HistorySummary Entry(
        string id, DateTime at, string category = ActivityCategory.Lyrics, string tint = ActivityTint.Ok,
        string? albumArtist = "Artist", string? album = "Album")
        => new(id, "kind", category, id, null, tint, albumArtist, album, null, null, 1, at, null, []);

    private static IActivitySource[] Fixed(params HistorySummary[] summaries)
        => [new FixedSource(summaries)];

    [Fact]
    public async Task ArtistAndAlbumFilters_MatchIgnoringCase_BeforeTheCounts()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var sources = Fixed(
            Entry("a", Now, albumArtist: "Daft Punk", album: "Discovery"),
            Entry("b", Now, albumArtist: "Daft Punk", album: "Homework", category: ActivityCategory.Written),
            Entry("c", Now, albumArtist: "Air", album: "Discovery"));

        var byArtist = await Feed(db, sources, artist: "daft punk");
        Assert.Equal(["a", "b"], byArtist.Summaries.Select(s => s.Id));
        Assert.Equal(1, byArtist.CategoryCounts[ActivityCategory.Lyrics]);
        Assert.Equal(1, byArtist.CategoryCounts[ActivityCategory.Written]);

        var byAlbum = await Feed(db, sources, album: "DISCOVERY");
        Assert.Equal(["a", "c"], byAlbum.Summaries.Select(s => s.Id));
        Assert.False(byAlbum.CategoryCounts.ContainsKey(ActivityCategory.Written));

        var blank = await Feed(db, sources, artist: " ", album: "");
        Assert.Equal(3, blank.Summaries.Count);
    }

    [Fact]
    public async Task ProblemsOnly_KeepsWarnAndErrorEntries()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var sources = Fixed(
            Entry("ok", Now, tint: ActivityTint.Ok),
            Entry("info", Now, tint: ActivityTint.Info),
            Entry("warn", Now, tint: ActivityTint.Warn),
            Entry("error", Now, tint: ActivityTint.Error));

        var feed = await Feed(db, sources, problems: true);

        Assert.Equal(["error", "warn"], feed.Summaries.Select(s => s.Id));
        Assert.Equal(4, (await Feed(db, sources, problems: false)).Summaries.Count);
    }

    [Fact]
    public async Task CategoryFilter_TakesACommaListIgnoringCaseAndSpaces_AndTheTotalCountsTheFilteredSet()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var sources = Fixed(
            Entry("l", Now, category: ActivityCategory.Lyrics),
            Entry("w", Now, category: ActivityCategory.Written),
            Entry("a", Now, category: ActivityCategory.Artwork));

        var feed = await Feed(db, sources, category: " Lyrics , ARTWORK,,bogus");

        Assert.Equal(["a", "l"], feed.Summaries.Select(s => s.Id));
        Assert.Equal(2, feed.TotalEventsInWindow);
        Assert.Equal(3, feed.CategoryCounts.Values.Sum());
    }

    [Fact]
    public async Task Entries_AreNewestFirst_ThenByOrdinalId()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var sources = Fixed(
            Entry("b", Now),
            Entry("B", Now),
            Entry("a", Now.AddMinutes(-1)),
            Entry("c", Now.AddMinutes(1)));

        var feed = await Feed(db, sources);

        Assert.Equal(["c", "B", "b", "a"], feed.Summaries.Select(s => s.Id));
    }

    [Fact]
    public async Task NextCursor_IsTheLastEntrysRoundTripTimeAndId_AndTheTotalIgnoresTheCursor()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var sources = Fixed(Entry("x", Now), Entry("y", Now), Entry("z", Now.AddMinutes(-1)));

        var first = await Feed(db, sources, take: 2);
        Assert.Equal(["x", "y"], first.Summaries.Select(s => s.Id));
        Assert.Equal("2026-09-14T12:00:00.0000000Z|y", first.NextCursor);
        Assert.Equal(3, first.TotalEventsInWindow);

        var second = await Feed(db, sources, take: 2, cursor: first.NextCursor);
        Assert.Equal(["z"], second.Summaries.Select(s => s.Id));
        Assert.Null(second.NextCursor);
        Assert.Equal(3, second.TotalEventsInWindow);
    }

    [Fact]
    public async Task ACursorWithoutAnId_ResumesAtThatInstant_AndAnUnreadableCursorStartsOver()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var sources = Fixed(Entry("x", Now.AddMinutes(1)), Entry("y", Now), Entry("z", Now.AddMinutes(-1)));

        var timeOnly = await Feed(db, sources, cursor: "2026-09-14T12:00:00.0000000Z");
        Assert.Equal(["y", "z"], timeOnly.Summaries.Select(s => s.Id));

        var junk = await Feed(db, sources, cursor: "not-a-time|y");
        Assert.Equal(["x", "y", "z"], junk.Summaries.Select(s => s.Id));
    }

    [Fact]
    public async Task PageSize_DefaultsTo50_AndIsClampedBetween1And200()
    {
        using var db = new MusicHoarderDbContext(NewOptions());
        var sources = Fixed(Enumerable.Range(0, 250).Select(i => Entry($"e{i:D3}", Now.AddSeconds(-i))).ToArray());

        Assert.Equal(50, (await Feed(db, sources)).Summaries.Count);
        Assert.Single((await Feed(db, sources, take: 0)).Summaries);
        Assert.Single((await Feed(db, sources, take: -5)).Summaries);
        Assert.Equal(200, (await Feed(db, sources, take: 500)).Summaries.Count);
    }

    private sealed class FixedSource(IReadOnlyList<HistorySummary> summaries) : IActivitySource
    {
        public IReadOnlySet<string> Categories { get; } = new HashSet<string>(ActivityCategory.All, StringComparer.Ordinal);

        public Task<IReadOnlyList<HistorySummary>> CollectAsync(ActivityWindow window, CancellationToken ct)
            => Task.FromResult(summaries);

        public Task<IReadOnlyList<HistorySummary>> CollectAsync(
            MusicHoarderDbContext db, ActivityWindow window, CancellationToken ct)
            => Task.FromResult(summaries);
    }

    private sealed class StubCurrentUser(Guid userId) : ICurrentUserAccessor
    {
        public CurrentUser? User { get; } = new(userId, "owner@test", UserRole.Admin, "Owner");
        public Guid UserId => userId;
    }
}
