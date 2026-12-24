using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// Provider-chain semantics: fall through only on NotFound, stop on success, stop on a transient
/// error, and record which provider actually fulfilled (or last attempted) each item.
/// </summary>
public class WishlistDownloadProcessorChainTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task Chain_FirstProviderNotFound_FallsThroughToSecond()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("t1"));
        await db.SaveChangesAsync();

        var slskd = new NamedFakeProvider("slskd", _ => DownloadResult.Missing("nothing on soulseek"));
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Ok("/downloads/x.opus"));
        var processor = CreateProcessor([slskd, ytdlp], ["slskd", "yt-dlp"]);

        var (_, downloaded) = await processor.ProcessBatchAsync(db, Owner, default);

        Assert.Equal(1, downloaded);
        Assert.Equal(1, slskd.Calls);
        Assert.Equal(1, ytdlp.Calls);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
        Assert.Equal("yt-dlp", item.DownloadProvider);
    }

    [Fact]
    public async Task Chain_FirstProviderSucceeds_SecondNeverCalled()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("t1"));
        await db.SaveChangesAsync();

        var slskd = new NamedFakeProvider("slskd", _ => DownloadResult.Ok("/downloads/x.flac"));
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Ok("/downloads/x.opus"));
        var processor = CreateProcessor([slskd, ytdlp], ["slskd", "yt-dlp"]);

        await processor.ProcessBatchAsync(db, Owner, default);

        Assert.Equal(1, slskd.Calls);
        Assert.Equal(0, ytdlp.Calls);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("slskd", item.DownloadProvider);
    }

    [Fact]
    public async Task Chain_FirstProviderTransientError_StopsChainAndFailsItem()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("t1"));
        await db.SaveChangesAsync();

        var slskd = new NamedFakeProvider("slskd", _ => DownloadResult.Failed("slskd unreachable"));
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Ok("/downloads/x.opus"));
        var processor = CreateProcessor([slskd, ytdlp], ["slskd", "yt-dlp"]);

        var (_, downloaded) = await processor.ProcessBatchAsync(db, Owner, default);

        Assert.Equal(0, downloaded);
        Assert.Equal(0, ytdlp.Calls); // error must NOT burn the fallback's quota
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Failed, item.Status);
        Assert.Equal("slskd", item.DownloadProvider);
    }

    [Fact]
    public async Task Chain_AllUnavailable_DefersWithoutBumpingAttempts()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("t1"));
        await db.SaveChangesAsync();

        var spotiflac = new NamedFakeProvider("spotiflac", _ => DownloadResult.ProviderUnavailable("dns"));
        var slskd = new NamedFakeProvider("slskd", _ => DownloadResult.ProviderUnavailable("refused"));
        var processor = CreateProcessor([spotiflac, slskd], ["spotiflac", "slskd"]);

        var before = DateTime.UtcNow;
        await processor.ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Failed, item.Status);
        Assert.Equal(0, item.AttemptCount); // nothing was actually tried against the track
        Assert.NotNull(item.NextAttemptAtUtc); // ...so it is scheduled, never parked
        Assert.InRange(item.NextAttemptAtUtc!.Value, before.AddMinutes(29), DateTime.UtcNow.AddMinutes(31));
        Assert.StartsWith("spotiflac unavailable", item.LastError);
        Assert.Null(item.FallbackFromProvider);
    }

    [Fact]
    public async Task Chain_UnavailableThenNotFound_Defers_NotNotFound()
    {
        // The down provider might well have had the track; "not found" from the fallback alone is not
        // a verdict on it.
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("t1"));
        await db.SaveChangesAsync();

        var spotiflac = new NamedFakeProvider("spotiflac", _ => DownloadResult.ProviderUnavailable("dns"));
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Missing("no results"));
        var processor = CreateProcessor([spotiflac, ytdlp], ["spotiflac", "yt-dlp"]);

        await processor.ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Failed, item.Status);
        Assert.NotNull(item.NextAttemptAtUtc);
        Assert.Equal(0, item.AttemptCount);
    }

    [Fact]
    public async Task Chain_UnavailableThenTransientError_WaitsLongerWithoutUsingAnAttempt()
    {
        // The preferred provider was never asked, so a failing fallback must not use up the track's
        // attempts: an outage longer than the attempt cap would park every wanted song. The fallback
        // did fail, though, so it is not asked again every base delay either.
        await using var db = CreateDbContext();
        var pending = MakePending("t1");
        pending.AttemptCount = 4; // one short of the cap
        db.WishlistItems.Add(pending);
        await db.SaveChangesAsync();

        var spotiflac = new NamedFakeProvider("spotiflac", _ => DownloadResult.ProviderUnavailable("dns"));
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Failed("Sign in to confirm"));
        var processor = CreateProcessor([spotiflac, ytdlp], ["spotiflac", "yt-dlp"]);

        var before = DateTime.UtcNow;
        await processor.ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Failed, item.Status);
        Assert.Equal(4, item.AttemptCount);
        Assert.Equal("spotiflac unavailable: yt-dlp failed: Sign in to confirm", item.LastError);
        // The wait before the last counted attempt: 30 min doubled three times.
        Assert.InRange(item.NextAttemptAtUtc!.Value, before.AddMinutes(239), DateTime.UtcNow.AddMinutes(241));
    }

    [Fact]
    public async Task Chain_AllProvidersNotFound_ItemGoesNotFound()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("t1"));
        await db.SaveChangesAsync();

        var slskd = new NamedFakeProvider("slskd", _ => DownloadResult.Missing("no"));
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Missing("also no"));
        var processor = CreateProcessor([slskd, ytdlp], ["slskd", "yt-dlp"]);

        await processor.ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.NotFound, item.Status);
        Assert.Equal("yt-dlp", item.DownloadProvider); // last attempted
    }

    [Fact]
    public void ResolveProviders_EmptyChain_FallsBackToLegacySingleProvider()
    {
        var slskd = new NamedFakeProvider("slskd", _ => DownloadResult.Missing(""));
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Missing(""));
        var processor = CreateProcessor([slskd, ytdlp], chain: [], legacyName: "yt-dlp");

        var resolved = processor.ResolveProviders();

        Assert.Single(resolved);
        Assert.Equal("yt-dlp", resolved[0].Name);
    }

    [Fact]
    public void ResolveProviders_UnknownNamesSkipped_DuplicatesCollapsed()
    {
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Missing(""));
        var processor = CreateProcessor([ytdlp], chain: ["slskd", "yt-dlp", "yt-dlp"]);

        var resolved = processor.ResolveProviders();

        Assert.Single(resolved);
        Assert.Equal("yt-dlp", resolved[0].Name);
    }

    [Fact]
    public async Task A_reported_source_is_not_fetched_again_for_the_track_it_was_reported_for()
    {
        await using var db = CreateDbContext();
        var reported = MakePending("t1");
        var other = MakePending("t2");
        db.WishlistItems.AddRange(reported, other);
        await db.SaveChangesAsync();
        db.SongReports.AddRange(
            Report(reported, "streaming", sourceId: null),
            Report(reported, "yt-dlp", sourceId: "wrong-video"),
            Report(reported, "yt-dlp", sourceId: "theirs", owner: Guid.NewGuid()));
        await db.SaveChangesAsync();

        var streaming = new NamedFakeProvider("streaming", _ => DownloadResult.Ok("/downloads/s.flac"));
        var rejected = new System.Collections.Concurrent.ConcurrentDictionary<string, string[]>();
        var ytdlp = new NamedFakeProvider("yt-dlp", req =>
        {
            rejected[req.SpotifyTrackId!] = [.. req.RejectedSourceIds ?? new HashSet<string>()];
            return DownloadResult.Ok("/downloads/x.opus", "right-video");
        });

        await CreateProcessor([streaming, ytdlp], ["streaming", "yt-dlp"]).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(("yt-dlp", "streaming"), (reported.DownloadProvider, other.DownloadProvider));
        Assert.Equal(["wrong-video"], Assert.Single(rejected).Value);
    }

    /// <summary>In folder mode a plain report only took the file away: retrying the track fetches it as before.</summary>
    [Theory]
    [InlineData(true, 0, WishlistItemStatus.NotFound)]
    [InlineData(false, 1, WishlistItemStatus.Downloaded)]
    public async Task A_track_only_the_reported_source_has_is_not_found_once_another_copy_was_asked_for(
        bool replacement, int calls, WishlistItemStatus expected)
    {
        await using var db = CreateDbContext();
        var item = MakePending("t1");
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
        var report = Report(item, "streaming", sourceId: null);
        report.ReplacementRequested = replacement;
        db.SongReports.Add(report);
        await db.SaveChangesAsync();
        var streaming = new NamedFakeProvider("streaming", _ => DownloadResult.Ok("/downloads/s.flac"));

        await CreateProcessor([streaming], ["streaming"]).ProcessBatchAsync(db, Owner, default);

        Assert.Equal((calls, expected), (streaming.Calls, item.Status));
    }

    [Fact]
    public async Task A_link_somebody_pasted_is_fetched_though_it_was_reported()
    {
        await using var db = CreateDbContext();
        var item = MakePending("t1");
        (item.SourceUrl, item.YouTubeVideoId) = ("https://www.youtube.com/watch?v=wrong-video", "wrong-video");
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
        db.SongReports.Add(Report(item, "yt-dlp", sourceId: null));
        await db.SaveChangesAsync();
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Ok("/downloads/x.opus", "wrong-video"));

        await CreateProcessor([ytdlp], ["yt-dlp"]).ProcessBatchAsync(db, Owner, default);

        Assert.Equal((1, WishlistItemStatus.Downloaded), (ytdlp.Calls, item.Status));
    }

    [Theory]
    [InlineData(true, WishlistItemStatus.Downloaded)]
    [InlineData(false, WishlistItemStatus.SkippedOwned)]
    public async Task A_song_removed_since_it_was_matched_is_downloaded_again(bool removed, WishlistItemStatus expected)
    {
        await using var db = CreateDbContext();
        var song = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = "/downloads/old.opus",
            FileName = "old.opus",
            Extension = ".opus",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
        };
        if (removed) song.SoftDelete();
        db.Songs.Add(song);
        var item = MakePending("t1");
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "t1",
            MatchedSongId = song.Id,
            MatchStatus = (int)MusicHoarder.Api.Spotify.ComparisonMatchStatus.InLibrary,
        });
        await db.SaveChangesAsync();
        var ytdlp = new NamedFakeProvider("yt-dlp", _ => DownloadResult.Ok("/downloads/x.opus"));

        await CreateProcessor([ytdlp], ["yt-dlp"]).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(expected, item.Status);
    }

    private static SongReport Report(WishlistItem item, string provider, string? sourceId, Guid? owner = null) => new()
    {
        ReplacementRequested = true,
        OwnerUserId = owner ?? item.OwnerUserId,
        SpotifyTrackId = item.SpotifyTrackId,
        DownloadProvider = provider,
        DownloadedSourceId = sourceId,
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static WishlistItem MakePending(string trackId) => new()
    {
        OwnerUserId = Owner,
        SpotifyTrackId = trackId,
        Artist = "Artist",
        Title = "Title",
        Album = "Album",
        DurationMs = 200_000,
        Status = WishlistItemStatus.Pending,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private static WishlistDownloadProcessor CreateProcessor(
        IDownloadProvider[] providers, string[] chain, string legacyName = "yt-dlp")
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            DownloadDirectory = "/downloads",
            DownloadProvider = legacyName,
            DownloadProviders = chain,
            DownloadConcurrency = 2,
        });
        return new WishlistDownloadProcessor(
            providers,
            new DownloadProgressTracker(),
            new FakeMusicVideoDownloader(),
            new MusicVideoChannel(),
            new FakeDownloadArtworkEmbedder(),
            new MusicHoarder.Api.Assets.AudioAssetRegistry(options, TimeProvider.System, NullLogger<MusicHoarder.Api.Assets.AudioAssetRegistry>.Instance),
            TestDownloadedSongRows.Create(),
            options,
            NullLogger<WishlistDownloadProcessor>.Instance);
    }

    private static MusicHoarderDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private sealed class NamedFakeProvider(string name, Func<DownloadRequest, DownloadResult> fn) : IDownloadProvider
    {
        private int _calls;
        public int Calls => _calls;

        public string Name => name;

        public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(fn(req));
        }
    }
}
