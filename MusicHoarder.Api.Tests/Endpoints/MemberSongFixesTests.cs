using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Library;
using static MusicHoarder.Api.Endpoints.SongReportsEndpoints;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// A member puts right a wrong song in their own library: removes it, reports it and gets another copy,
/// or decides an uncertain match. Another account's songs and the shared file stay as they were.
/// </summary>
public class MemberSongFixesTests
{
    private const string StoredFile = "/downloads/content/ab/cd/shared.opus";

    private static readonly CurrentUser Alice = Member(TestUsers.FriendId, Capability.TrackListening | Capability.DownloadMusic);
    private static readonly CurrentUser Listener = Alice with { Capabilities = Capability.TrackListening };

    private readonly string _database = Guid.NewGuid().ToString("N");
    private readonly MockFileSystem _files = new(new Dictionary<string, MockFileData> { [StoredFile] = new("audio") });
    private readonly MusicEnricherOptions _options = new()
    {
        SourceDirectory = "/source",
        DestinationDirectory = "/dest",
        DownloadDirectory = "/downloads",
        EnableWishlistDownloads = true,
        StorageMode = StorageMode.Hosted,
    };

    public static TheoryData<string, string, object?> Writes => new()
    {
        { "DELETE", "/songs/{0}", null },
        { "POST", "/api/songs/{0}/report", new ReportSongRequest("WrongSong", null, true) },
        { "POST", "/api/songs/{0}/report", new ReportSongRequest("WrongSong", null, null, Replace: true) },
        { "PATCH", "/songs/{0}/manual-review", new ManualReviewRequest("approve", Title: "Changed") },
        { "POST", "/songs/{0}/reset-enrichment", null },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task Another_accounts_song_is_not_found_and_does_not_change(string method, string path, object? body)
    {
        var bobs = await AddSongAsync(TestUsers.SecondFriendId);

        var outcome = await SendAsync(Alice, method, string.Format(path, bobs), body);

        Assert.Equal(StatusCodes.Status404NotFound, outcome.Status);
        var song = await SongAsync(bobs);
        Assert.Equal((false, "Song", EnrichmentStatus.NeedsReview), (song.IsDeleted, song.Title, song.EnrichmentStatus));
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task The_demo_account_changes_nothing(string method, string path, object? body)
    {
        var demos = await AddSongAsync(TestUsers.DemoId);

        var outcome = await SendAsync(TestCurrentUserAccessor.DemoUser, method, string.Format(path, demos), body);

        Assert.Equal((StatusCodes.Status403Forbidden, "demo_read_only"), (outcome.Status, outcome.Error));
        Assert.False((await SongAsync(demos)).IsDeleted);
    }

    [Fact]
    public async Task Bulk_approval_decides_the_callers_own_songs_only()
    {
        static void WithCandidate(SongMetadata song)
        {
            var candidate = new EnrichmentProviderResult(
                "Artist", "Artist", "Song", 2024, 1, null, null, null, null, null,
                "SpotifyAPI", 0.9, [], EnrichmentStatus.Matched, Album: "Album");
            song.ProviderAttempts.Add(new SongProviderAttempt
            {
                Provider = EnrichmentProvider.SpotifyAPI, Status = ProviderAttemptStatus.Matched,
                MatchedDataJson = System.Text.Json.JsonSerializer.Serialize(candidate),
            });
            song.MarkProviderNeedsReview("SpotifyAPI", 0.9, null);
        }
        var mine = await AddSongAsync(Alice.Id, WithCandidate);
        var bobs = await AddSongAsync(TestUsers.SecondFriendId, WithCandidate);

        var outcome = await SendAsync(Alice, "POST", "/songs/bulk-approve", new BulkApproveRequest(0));

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        Assert.Equal((EnrichmentStatus.Matched, true), ((await SongAsync(mine)).EnrichmentStatus, (await SongAsync(mine)).IsBuilt));
        Assert.Equal(EnrichmentStatus.NeedsReview, (await SongAsync(bobs)).EnrichmentStatus);
    }

    [Fact]
    public async Task A_removed_song_is_not_matched_again()
    {
        var mine = await AddSongAsync(Alice.Id, song => song.SoftDelete());

        var outcome = await SendAsync(Alice, "POST", $"/songs/{mine}/reset-enrichment");

        Assert.Equal(StatusCodes.Status404NotFound, outcome.Status);
    }

    [Fact]
    public async Task Removing_a_song_leaves_the_file_and_the_other_library_alone()
    {
        var mine = await AddSongAsync(Alice.Id);
        var bobs = await AddSongAsync(TestUsers.SecondFriendId);

        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(Listener, "DELETE", $"/songs/{mine}")).Status);

        Assert.True((await SongAsync(mine)).IsDeleted);
        Assert.False((await SongAsync(bobs)).IsDeleted);
        Assert.True(_files.FileExists(StoredFile));
    }

    [Fact]
    public async Task Another_copy_is_requested_from_another_source_and_the_file_stays_even_for_its_last_song()
    {
        var mine = await AddSongAsync(Alice.Id);
        var fetched = await AddRequestAsync(Alice.Id, mine, WishlistItemStatus.Downloaded);
        var alsoWanted = await AddRequestAsync(Alice.Id, mine, WishlistItemStatus.SkippedOwned);

        var outcome = await SendAsync(
            Alice, "POST", $"/api/songs/{mine}/report", new ReportSongRequest("WrongVersion", null, null, Replace: true));

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        Assert.Equal(fetched, outcome.Body!.Value.GetProperty("replacementItemId").GetInt32());
        // The source is on record, and is not the member's to see.
        Assert.Null(outcome.Text("downloadProvider"));
        Assert.Null(outcome.Text("downloadedSourceId"));
        Assert.Null(outcome.Text("fileName"));

        await using var db = Db();
        var report = await db.SongReports.SingleAsync();
        Assert.Equal(("yt-dlp", "wrong-video"), (report.DownloadProvider, report.DownloadedSourceId));
        var again = await db.WishlistItems.SingleAsync(w => w.Id == fetched);
        Assert.Equal(WishlistItemStatus.Pending, again.Status);
        Assert.Null(again.SourceUrl);
        Assert.Equal("wrong-video", again.YouTubeVideoId);
        // Waits for the replacement, then links to it.
        Assert.NotNull((await db.WishlistItems.SingleAsync(w => w.Id == alsoWanted)).NextAttemptAtUtc);
        Assert.True((await SongAsync(mine)).IsDeleted);
        Assert.True(_files.FileExists(StoredFile));
        Assert.Null((await db.AudioAssets.SingleAsync()).PurgedAtUtc);
    }

    [Fact]
    public async Task A_song_whose_request_is_gone_is_requested_under_the_names_it_arrived_with()
    {
        var mine = await AddSongAsync(Alice.Id, song =>
        {
            song.CaptureOriginalMetadata();
            song.Title = "What a wrong match made of it";
        });

        await SendAsync(Alice, "POST", $"/api/songs/{mine}/report", new ReportSongRequest("WrongSong", null, null, Replace: true));

        await using var db = Db();
        var item = await db.WishlistItems.SingleAsync();
        Assert.Equal((Alice.Id, "Song", "Artist", 0), (item.OwnerUserId, item.Title, item.Artist, item.DurationMs));
        Assert.Equal(item.Id, (await db.SongReports.SingleAsync()).WishlistItemId);
    }

    [Fact]
    public async Task Another_copy_needs_the_right_to_download_and_a_plain_report_does_not()
    {
        var mine = await AddSongAsync(Alice.Id);

        var refused = await SendAsync(
            Listener, "POST", $"/api/songs/{mine}/report", new ReportSongRequest("WrongSong", null, null, Replace: true));
        Assert.Equal((StatusCodes.Status403Forbidden, "capability_required"), (refused.Status, refused.Error));
        Assert.False((await SongAsync(mine)).IsDeleted);

        var reported = await SendAsync(Listener, "POST", $"/api/songs/{mine}/report", new ReportSongRequest("WrongSong", null, true));
        Assert.Equal(StatusCodes.Status200OK, reported.Status);
        Assert.True((await SongAsync(mine)).IsDeleted);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task Other_requests_for_the_song_wait_for_the_replacement_only_within_the_quota(int limit, bool waits)
    {
        _options.MemberMaxOutstandingRequests = limit;
        var mine = await AddSongAsync(Alice.Id);
        var fetched = await AddRequestAsync(Alice.Id, mine, WishlistItemStatus.Downloaded);
        var alsoWanted = await AddRequestAsync(Alice.Id, mine, WishlistItemStatus.SkippedOwned);

        await SendAsync(
            Alice, "POST", $"/api/songs/{mine}/report", new ReportSongRequest("WrongSong", null, null, Replace: true));

        await using var db = Db();
        Assert.Equal(WishlistItemStatus.Pending, (await db.WishlistItems.SingleAsync(w => w.Id == fetched)).Status);
        Assert.Equal(waits, (await db.WishlistItems.SingleAsync(w => w.Id == alsoWanted)).NextAttemptAtUtc is not null);
    }

    [Fact]
    public async Task A_full_request_quota_leaves_the_song_where_it_is()
    {
        _options.MemberMaxOutstandingRequests = 1;
        var mine = await AddSongAsync(Alice.Id);
        await AddRequestAsync(Alice.Id, mine, WishlistItemStatus.Downloaded);
        await AddRequestAsync(Alice.Id, songId: null, WishlistItemStatus.Pending);

        var outcome = await SendAsync(
            Alice, "POST", $"/api/songs/{mine}/report", new ReportSongRequest("WrongSong", null, null, Replace: true));

        Assert.True(outcome.Refused);
        Assert.False((await SongAsync(mine)).IsDeleted);
        await using var db = Db();
        Assert.Empty(await db.SongReports.ToListAsync());
    }

    [Fact]
    public async Task Deciding_a_match_keeps_the_song_in_the_library_and_can_be_undone()
    {
        var mine = await AddSongAsync(Alice.Id);

        await SendAsync(Listener, "PATCH", $"/songs/{mine}/manual-review", new ManualReviewRequest("approve", Title: "Right name"));
        var approved = await SongAsync(mine);
        Assert.Equal(("Right name", EnrichmentStatus.Matched, true), (approved.Title, approved.EnrichmentStatus, approved.IsBuilt));

        await SendAsync(Listener, "POST", $"/songs/{mine}/reset-enrichment?restoreOriginalMetadata=true&force=true");
        var undone = await SongAsync(mine);
        Assert.Equal(("Song", EnrichmentStatus.Pending, true), (undone.Title, undone.EnrichmentStatus, undone.IsBuilt));
    }

    [Fact]
    public async Task A_name_longer_than_a_tag_may_be_is_refused()
    {
        var mine = await AddSongAsync(Alice.Id);

        var outcome = await SendAsync(
            Alice, "PATCH", $"/songs/{mine}/manual-review", new ManualReviewRequest("approve", Title: new string('a', 513)));

        Assert.Equal(StatusCodes.Status400BadRequest, outcome.Status);
    }

    private Task<RouteOutcome> SendAsync(CurrentUser caller, string method, string path, object? body = null)
    {
        var jobs = new JobManager();
        return RouteHarness.SendAsync(caller, method, path, services =>
        {
            services.AddScoped(_ => new MusicHoarderDbContext(DbOptions(), new TestCurrentUserAccessor(caller)));
            services.AddSingleton<IFileSystem>(_files);
            services.AddSingleton<ILibraryDestinationCleaner>(new LibraryDestinationCleaner(_files));
            var enricherOpts = new MutableOptionsMonitor<MusicEnricherOptions>(_options);
            services.AddSingleton<IOptions<MusicEnricherOptions>>(enricherOpts);
            services.AddSingleton<IOptionsMonitor<MusicEnricherOptions>>(enricherOpts);
            services.AddSingleton<IOptionsMonitor<SlskdOptions>>(new MutableOptionsMonitor<SlskdOptions>(new SlskdOptions()));
            services.AddSingleton<AudioAssetRegistry>();
            services.AddScoped<SongReportService>();
            services.AddScoped(sp => TestReplacedState.For(sp.GetRequiredService<MusicHoarderDbContext>()));
            services.AddSingleton(jobs);
            services.AddSingleton(new EnrichmentPipelineChannel(jobs, new EnrichmentProgressTracker()));
        }, body);
    }

    private DbContextOptions DbOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(_database).Options;

    private MusicHoarderDbContext Db() => new(DbOptions());

    private async Task<SongMetadata> SongAsync(int id)
    {
        await using var db = Db();
        return await db.Songs.SingleAsync(s => s.Id == id);
    }

    /// <summary>A built, uncertain song of <paramref name="owner"/> on the one stored file.</summary>
    private async Task<int> AddSongAsync(Guid owner, Action<SongMetadata>? change = null)
    {
        await using var db = Db();
        var asset = await db.AudioAssets.SingleOrDefaultAsync()
            ?? new AudioAsset { Sha256 = new string('a', 64), StoragePath = StoredFile, Container = "opus", SizeBytes = 5 };
        var song = new SongMetadata
        {
            OwnerUserId = owner,
            SourcePath = StoredFile,
            FileName = "shared.opus",
            Extension = ".opus",
            FileSizeBytes = 5,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = "Song",
            Artist = "Artist",
            AudioAsset = asset,
            EnrichmentStatus = EnrichmentStatus.NeedsReview,
            MatchConfidence = 0.8,
        };
        song.MarkBuiltInPlace();
        change?.Invoke(song);
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        return song.Id;
    }

    private async Task<int> AddRequestAsync(Guid owner, int? songId, WishlistItemStatus status)
    {
        await using var db = Db();
        var fetched = status == WishlistItemStatus.Downloaded;
        var item = new WishlistItem
        {
            OwnerUserId = owner,
            Title = "Song",
            Artist = "Artist",
            Status = status,
            DownloadedSongId = songId,
            DownloadedFilePath = fetched ? StoredFile : null,
            DownloadProvider = fetched ? "yt-dlp" : null,
            DownloadedSourceId = fetched ? "wrong-video" : null,
            YouTubeVideoId = fetched ? "wrong-video" : null,
            SourceUrl = fetched ? "https://www.youtube.com/watch?v=wrong-video" : null,
        };
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private static CurrentUser Member(Guid id, Capability capabilities) =>
        new(id, "member@test.local", UserRole.Member, "Member", capabilities);
}
