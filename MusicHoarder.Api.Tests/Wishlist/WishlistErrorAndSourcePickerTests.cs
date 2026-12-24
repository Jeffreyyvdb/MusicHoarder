using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Download;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Wishlist;

public class WishlistErrorAndSourcePickerTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task Processor_records_per_provider_attempts_without_overwriting_with_not_reached()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("t1"));
        await db.SaveChangesAsync();

        var spotiflac = new FakeProvider("spotiflac", _ => DownloadResult.ProviderUnavailable("spotiflac container down"));
        var ytdlp = new FakeProvider("yt-dlp", _ => DownloadResult.Missing("no matching video found"));
        var processor = CreateProcessor([spotiflac, ytdlp], ["spotiflac", "yt-dlp"]);

        await processor.ProcessBatchAsync(db, Owner, CancellationToken.None);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Failed, item.Status);
        Assert.DoesNotContain("not reached", item.LastError ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("spotiflac container down", item.LastError ?? "");

        var attempts = WishlistItem.ParseProviderAttempts(item.ProviderAttemptsJson);
        Assert.Equal(2, attempts.Count);
        Assert.Equal("spotiflac", attempts[0].Provider);
        Assert.Equal("Unavailable", attempts[0].Status);
        Assert.Equal("spotiflac container down", attempts[0].Error);
        Assert.Equal("yt-dlp", attempts[1].Provider);
        Assert.Equal("NotFound", attempts[1].Status);
        Assert.Equal("no matching video found", attempts[1].Error);
    }

    [Fact]
    public async Task Processor_honors_preferred_download_provider_first()
    {
        await using var db = CreateDbContext();
        var pending = MakePending("t2");
        pending.PreferredDownloadProvider = "yt-dlp";
        pending.SourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
        db.WishlistItems.Add(pending);
        await db.SaveChangesAsync();

        var callOrder = new List<string>();
        var spotiflac = new FakeProvider("spotiflac", _ =>
        {
            callOrder.Add("spotiflac");
            return DownloadResult.Ok("/downloads/sp.flac");
        });
        var ytdlp = new FakeProvider("yt-dlp", _ =>
        {
            callOrder.Add("yt-dlp");
            return DownloadResult.Ok("/downloads/yt.opus");
        });
        var processor = CreateProcessor([spotiflac, ytdlp], ["spotiflac", "yt-dlp"]);

        var (_, downloaded) = await processor.ProcessBatchAsync(db, Owner, CancellationToken.None);

        Assert.Equal(1, downloaded);
        Assert.Equal(["yt-dlp"], callOrder);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("yt-dlp", item.DownloadProvider);
        Assert.Null(item.PreferredDownloadProvider);
        Assert.Null(item.ProviderAttemptsJson);
    }

    [Theory]
    [InlineData("Failed", "HTTP Error 429: Too Many Requests from /srv/cookies.txt", MemberRequests.RateLimited)]
    [InlineData("Failed", "yt-dlp: Video unavailable. The uploader has not made this video available in your country", MemberRequests.GeoBlocked)]
    [InlineData("Failed", "yt-dlp: Sign in to confirm your age", MemberRequests.AgeRestricted)]
    [InlineData("Failed", "yt-dlp: Private video. Sign in if you've been granted access", MemberRequests.PrivateSource)]
    [InlineData("Failed", "yt-dlp timed out after 120s", MemberRequests.TimedOut)]
    [InlineData("Failed", "spotiflac unavailable (Connection refused to http://spotiflac:8080)", MemberRequests.ProviderUnavailable)]
    [InlineData("NotFound", "yt-dlp search returned no match", MemberRequests.NothingFound)]
    [InlineData("Failed", "yt-dlp exited 1: ERROR: unable to open /srv/music/cookies.txt", MemberRequests.DownloadFailed)]
    public void WithoutHostDetails_returns_safe_categorized_errors_and_strips_provider_attempts(
        string status, string rawError, string expectedMessage)
    {
        var dto = new WishlistItemDto(
            Id: 1,
            SpotifyTrackId: null,
            DeezerTrackId: null,
            Title: "Track",
            Artist: "Artist",
            Album: null,
            Isrc: null,
            DurationMs: 180_000,
            AlbumArt: null,
            SpotifyAddedAtUtc: null,
            Status: status,
            DownloadProvider: "yt-dlp",
            DownloadedFilePath: "/srv/music/track.opus",
            DownloadedSongId: null,
            AttemptCount: 1,
            LastError: rawError,
            NextAttemptAtUtc: null,
            FallbackFromProvider: "spotiflac",
            LibraryEnrichmentStatus: null,
            LibraryBuildStatus: null,
            CreatedAtUtc: DateTime.UtcNow,
            UpdatedAtUtc: DateTime.UtcNow,
            Origin: "User",
            ProviderAttempts: [new WishlistProviderAttempt("yt-dlp", "Error", rawError)]);

        var sanitized = dto.WithoutHostDetails();

        Assert.Equal(expectedMessage, sanitized.LastError);
        Assert.Null(sanitized.ProviderAttempts);
        Assert.Null(sanitized.DownloadProvider);
        Assert.Null(sanitized.DownloadedFilePath);
        Assert.DoesNotContain("/srv/", sanitized.LastError ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cookies", sanitized.LastError ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("yt-dlp", sanitized.LastError ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("spotiflac", sanitized.LastError ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Failed_download_keeps_the_picked_provider_for_the_next_retry()
    {
        await using var db = CreateDbContext();
        var pending = MakePending("t4");
        pending.PreferredDownloadProvider = "yt-dlp";
        pending.SourceUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
        db.WishlistItems.Add(pending);
        await db.SaveChangesAsync();
        var processor = CreateProcessor(
            [
                new FakeProvider("spotiflac", _ => DownloadResult.Missing("no match")),
                new FakeProvider("yt-dlp", _ => DownloadResult.Missing("no match")),
            ],
            ["spotiflac", "yt-dlp"]);

        await processor.ProcessBatchAsync(db, Owner, CancellationToken.None);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(item.LastError);
        Assert.Equal("yt-dlp", item.PreferredDownloadProvider);
    }

    [Fact]
    public async Task RetryItem_leaves_the_video_id_with_the_request_that_already_has_it()
    {
        await using var db = CreateDbContext();
        var holder = MakePending("t5");
        holder.YouTubeVideoId = "dQw4w9WgXcQ";
        var item = MakePending("t6");
        item.Status = WishlistItemStatus.Failed;
        db.WishlistItems.AddRange(holder, item);
        await db.SaveChangesAsync();

        await WishlistEndpoints.RetryItem(
            item.Id,
            new RetryWishlistItemRequest("https://youtu.be/dQw4w9WgXcQ", "yt-dlp"),
            db, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser), new JobManager(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()), CancellationToken.None);

        var reloaded = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == item.Id);
        Assert.Null(reloaded.YouTubeVideoId);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", reloaded.SourceUrl);
    }

    [Fact]
    public async Task RetryItem_accepts_sourceUrl_and_provider_and_rejects_invalid_url()
    {
        await using var db = CreateDbContext();
        var item = MakePending("t3");
        item.Status = WishlistItemStatus.Failed;
        item.LastError = "failed";
        item.SetProviderAttempts([new WishlistProviderAttempt("yt-dlp", "error", "boom")]);
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var ownerAccessor = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
        var jobs = new JobManager();
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions());

        // Invalid URL -> 400
        var bad = await WishlistEndpoints.RetryItem(
            item.Id,
            new RetryWishlistItemRequest("https://example.com/not-youtube", "yt-dlp"),
            db, ownerAccessor, jobs, opts, CancellationToken.None);
        Assert.NotNull(bad);
        var badStatus = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(bad);
        Assert.Equal(400, badStatus.StatusCode);

        // Valid YouTube URL -> 200, sets canonical URL, video ID, preferred provider, clears attempts
        var ok = await WishlistEndpoints.RetryItem(
            item.Id,
            new RetryWishlistItemRequest("https://youtu.be/dQw4w9WgXcQ", "yt-dlp"),
            db, ownerAccessor, jobs, opts, CancellationToken.None);
        Assert.NotNull(ok);
        var okStatus = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(ok);
        Assert.Equal(200, okStatus.StatusCode);

        var reloaded = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == item.Id);
        Assert.Equal(WishlistItemStatus.Pending, reloaded.Status);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", reloaded.SourceUrl);
        Assert.Equal("dQw4w9WgXcQ", reloaded.YouTubeVideoId);
        Assert.Equal("yt-dlp", reloaded.PreferredDownloadProvider);
        Assert.Null(reloaded.ProviderAttemptsJson);
        Assert.Null(reloaded.LastError);
    }

    private static MusicHoarderDbContext CreateDbContext()
    {
        var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(opts);
    }

    private static WishlistItem MakePending(string trackId) => new()
    {
        OwnerUserId = Owner,
        SpotifyTrackId = trackId,
        Title = "Track " + trackId,
        Artist = "Artist " + trackId,
        Status = WishlistItemStatus.Pending,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private static WishlistDownloadProcessor CreateProcessor(IDownloadProvider[] providers, string[] order)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            DownloadDirectory = "/downloads",
            DownloadProviders = order,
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

    private sealed class FakeProvider(string name, Func<DownloadRequest, DownloadResult> handler) : IDownloadProvider
    {
        public string Name => name;
        public Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken ct)
            => Task.FromResult(handler(request));
    }
}
