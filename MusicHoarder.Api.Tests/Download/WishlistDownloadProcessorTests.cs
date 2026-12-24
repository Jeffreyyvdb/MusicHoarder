using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Download;

public partial class WishlistDownloadProcessorTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private readonly List<string> tempFiles = [];

    [Fact]
    public async Task ProcessBatch_PossibleMatch_StillDownloads()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("track-1"));
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "track-1",
            MatchStatus = (int)ComparisonMatchStatus.PossibleMatch,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/src/wishlist/x.opus"));
        var processor = CreateProcessor(provider);

        var (_, downloaded) = await processor.ProcessBatchAsync(db, Owner, default);

        Assert.Equal(1, downloaded);
        Assert.Equal(1, provider.Calls);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
    }

    [Fact]
    public async Task ProcessBatch_SuccessfulDownload_StampsFileWithWishlistIdentity()
    {
        await using var db = CreateDbContext();
        var item = MakePending("track-1");
        item.Artist = "¥$";
        item.Title = "PROBLEMATIC";
        item.Album = "VULTURES 1";
        item.Isrc = "USUG12400001";
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        // The provider produces a real file carrying poisoned yt-dlp-style tags; the processor must
        // overwrite them with the wishlist's known Spotify identity before the scanner reads it.
        var produced = CopyFixtureToTemp("silence.mp3");
        using (var seed = TagLib.File.Create(produced))
        {
            seed.Tag.Performers = ["YouTube Channel"];
            seed.Tag.Title = "¥$ - PROBLEMATIC (Official Audio)";
            seed.Save();
        }

        var processor = CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Ok(produced)));
        await processor.ProcessBatchAsync(db, Owner, default);

        using var file = TagLib.File.Create(produced);
        Assert.Equal(["¥$"], file.Tag.Performers);
        Assert.Equal("PROBLEMATIC", file.Tag.Title);
        Assert.Equal("VULTURES 1", file.Tag.Album);
        Assert.Equal("USUG12400001", file.Tag.ISRC);
    }

    [Fact]
    public async Task ProcessBatch_SuccessfulDownload_EmbedsTheItemsCoverArt()
    {
        await using var db = CreateDbContext();
        var item = MakePending("track-1");
        item.AlbumArt = "https://i.scdn.example/cover.jpg";
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var embedder = new FakeDownloadArtworkEmbedder();
        var processor = CreateProcessor(
            new FakeDownloadProvider(_ => DownloadResult.Ok("/src/wishlist/song.opus")),
            artworkEmbedder: embedder);

        await processor.ProcessBatchAsync(db, Owner, default);

        var (filePath, imageUrl) = Assert.Single(embedder.Calls);
        Assert.Equal("/src/wishlist/song.opus", filePath);
        Assert.Equal("https://i.scdn.example/cover.jpg", imageUrl);
    }

    [Fact]
    public async Task ProcessBatch_PicksUpFailedItemWhoseRetryIsDue_AndBacksOffExponentially()
    {
        await using var db = CreateDbContext();
        var item = MakePending("track-1");
        item.Status = WishlistItemStatus.Failed;
        item.AttemptCount = 2;
        item.NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1); // due
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Failed("still broken"));
        var (processed, _) = await CreateProcessor(provider).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(1, processed);
        Assert.Equal(1, provider.Calls);
        var after = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Failed, after.Status);
        Assert.Equal(3, after.AttemptCount);
        // Third attempt: 30m · 2^(3-1) = 2h.
        Assert.InRange(after.NextAttemptAtUtc!.Value, DateTime.UtcNow.AddMinutes(119), DateTime.UtcNow.AddMinutes(121));
    }

    [Fact]
    public async Task ProcessBatch_SkipsFailedItemWhoseRetryIsInFuture_AndParkedOnes()
    {
        await using var db = CreateDbContext();
        var scheduled = MakePending("track-1");
        scheduled.Status = WishlistItemStatus.Failed;
        scheduled.NextAttemptAtUtc = DateTime.UtcNow.AddHours(1);
        var parked = MakePending("track-2");
        parked.Status = WishlistItemStatus.Failed;
        parked.NextAttemptAtUtc = null; // legacy / attempt cap reached
        db.WishlistItems.AddRange(scheduled, parked);
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/x.opus"));
        var (processed, _) = await CreateProcessor(provider).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(0, processed);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task ProcessBatch_ParksAfterMaxAttempts()
    {
        await using var db = CreateDbContext();
        var item = MakePending("track-1");
        item.Status = WishlistItemStatus.Failed;
        item.AttemptCount = 4;
        item.NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1);
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        await CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Failed("nope")))
            .ProcessBatchAsync(db, Owner, default);

        var after = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Failed, after.Status);
        Assert.Equal(5, after.AttemptCount);
        Assert.Null(after.NextAttemptAtUtc); // fifth attempt was the last automatic one
    }

    [Fact]
    public async Task ProcessBatch_FreshPendingGoesBeforeScheduledRetry()
    {
        await using var db = CreateDbContext();
        var retry = MakePending("track-retry");
        retry.Status = WishlistItemStatus.Failed;
        retry.NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1);
        retry.SpotifyAddedAtUtc = DateTime.UtcNow; // newer than the fresh one, but still second
        var fresh = MakePending("track-fresh");
        fresh.SpotifyAddedAtUtc = DateTime.UtcNow.AddDays(-1);
        db.WishlistItems.AddRange(retry, fresh);
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/x.opus"));
        await CreateProcessor(provider, batchSize: 1).ProcessBatchAsync(db, Owner, default);

        var done = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Status == WishlistItemStatus.Downloaded);
        Assert.Equal("track-fresh", done.SpotifyTrackId);
    }

    [Fact]
    public async Task ResetStaleDownloading_RevertsDownloadingItemsToPending()
    {
        await using var db = CreateDbContext();
        var stuck = MakePending("track-stuck");
        stuck.Status = WishlistItemStatus.Downloading; // leftover from a crash/restart mid-fetch
        var pending = MakePending("track-pending");
        var downloaded = MakePending("track-done");
        downloaded.Status = WishlistItemStatus.Downloaded;
        db.WishlistItems.AddRange(stuck, pending, downloaded);
        await db.SaveChangesAsync();

        var processor = CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Ok("x")));
        var reset = await processor.ResetStaleDownloadingAsync(db, Owner, default);

        Assert.Equal(1, reset);
        var byTrack = await db.WishlistItems.IgnoreQueryFilters()
            .ToDictionaryAsync(w => w.SpotifyTrackId!, w => w.Status);
        Assert.Equal(WishlistItemStatus.Pending, byTrack["track-stuck"]);   // reclaimed
        Assert.Equal(WishlistItemStatus.Pending, byTrack["track-pending"]); // untouched
        Assert.Equal(WishlistItemStatus.Downloaded, byTrack["track-done"]); // untouched
    }

    [Fact]
    public async Task LinkDownloadedItems_ReLinksWhenPreviousSongSoftDeletedAndFileReScanned()
    {
        await using var db = CreateDbContext();
        var deadSong = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = "/src/wishlist/song.opus",
            FileName = "song.opus",
            Extension = ".opus",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            DeletedAtUtc = DateTime.UtcNow, // soft-deleted
        };
        var liveSong = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = "/src/wishlist/song.opus", // same path, re-scanned
            FileName = "song.opus",
            Extension = ".opus",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
        };
        db.Songs.AddRange(deadSong, liveSong);
        await db.SaveChangesAsync();

        var item = MakePending("track-1");
        item.Status = WishlistItemStatus.Downloaded;
        item.DownloadedFilePath = "/src/wishlist/song.opus";
        item.DownloadedSongId = deadSong.Id; // linked to the now-soft-deleted song
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var processor = CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Ok("x")));
        var linked = await processor.LinkDownloadedItemsAsync(db, Owner, default);

        Assert.Equal(1, linked);
        var reloaded = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(liveSong.Id, reloaded.DownloadedSongId); // healed to the live song
    }

    [Fact]
    public async Task LinkDownloadedItems_ClearsDanglingLinkWhenSongSoftDeletedAndNoLiveSong()
    {
        await using var db = CreateDbContext();
        var deadSong = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = "/src/wishlist/gone.opus",
            FileName = "gone.opus",
            Extension = ".opus",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            DeletedAtUtc = DateTime.UtcNow,
        };
        db.Songs.Add(deadSong);
        await db.SaveChangesAsync();

        var item = MakePending("track-1");
        item.Status = WishlistItemStatus.Downloaded;
        item.DownloadedFilePath = "/src/wishlist/gone.opus";
        item.DownloadedSongId = deadSong.Id;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var processor = CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Ok("x")));
        var linked = await processor.LinkDownloadedItemsAsync(db, Owner, default);

        Assert.Equal(0, linked);
        var reloaded = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Null(reloaded.DownloadedSongId); // dangling link cleared
    }

    [Fact]
    public async Task LinkDownloadedItems_AlbumFillItem_StampsSongAsAlbumFill()
    {
        await using var db = CreateDbContext();
        var song = AddSong(db, "/downloads/fill.opus");
        db.WishlistItems.Add(MakeLinkable(song.SourcePath, WishlistItemOrigin.AlbumCompletion));
        await db.SaveChangesAsync();

        var linked = await CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Missing()))
            .LinkDownloadedItemsAsync(db, Owner, default);

        Assert.Equal(1, linked);
        var stamped = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == song.Id);
        Assert.Equal(SongAcquisitionIntent.AlbumFill, stamped.AcquisitionIntent);
    }

    [Fact]
    public async Task LinkDownloadedItems_OneUserRequestedLinkAmongFill_PromotesSongToExplicit()
    {
        // Explicit is absorbing: the owner liking an album-fill track on Spotify creates a second,
        // user-requested row pointing at the same song, and that alone moves it into "My music".
        await using var db = CreateDbContext();
        var song = AddSong(db, "/downloads/promoted.opus");
        db.WishlistItems.Add(MakeLinkable(song.SourcePath, WishlistItemOrigin.AlbumCompletion));
        db.WishlistItems.Add(MakeLinkable(song.SourcePath, WishlistItemOrigin.UserRequested, "track-liked"));
        await db.SaveChangesAsync();

        await CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Missing()))
            .LinkDownloadedItemsAsync(db, Owner, default);

        var stamped = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == song.Id);
        Assert.Equal(SongAcquisitionIntent.Explicit, stamped.AcquisitionIntent);
    }

    [Fact]
    public async Task ProcessBatch_MusicVideosEnabled_SameVideoId_RecordsSameSourceVideo()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("track-1"));
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/audio.opus", sourceId: "vid-1"));
        var videos = new FakeMusicVideoDownloader
        {
            OnDownload = req => MusicVideoDownloadResult.Ok("/downloads/videos/clip.mp4", req.PinnedIdOrUrl ?? "vid-1", 212),
        };
        var processor = CreateProcessor(provider, downloadMusicVideos: true, videoDownloader: videos);

        await processor.ProcessBatchAsync(db, Owner, default);

        // Pinned to the exact video the audio came from (offset 0 by construction downstream).
        var call = Assert.Single(videos.Calls);
        Assert.Equal("vid-1", call.PinnedIdOrUrl);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("/downloads/videos/clip.mp4", item.DownloadedVideoFilePath);
        Assert.Equal("vid-1", item.DownloadedVideoYouTubeId);
        Assert.True(item.DownloadedVideoIsSameSource);
    }

    [Fact]
    public async Task ProcessBatch_MusicVideosEnabled_NoAudioSourceId_NotSameSource()
    {
        // Audio from a provider without a video id (slskd/spotiflac) → the clip comes from a search
        // and can never be same-source, even when the fetch succeeds.
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("track-1"));
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/audio.flac"));
        var videos = new FakeMusicVideoDownloader
        {
            OnDownload = _ => MusicVideoDownloadResult.Ok("/downloads/videos/clip.mp4", "vid-9", null),
        };
        var processor = CreateProcessor(provider, downloadMusicVideos: true, videoDownloader: videos);

        await processor.ProcessBatchAsync(db, Owner, default);

        var call = Assert.Single(videos.Calls);
        Assert.Null(call.PinnedIdOrUrl);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("vid-9", item.DownloadedVideoYouTubeId);
        Assert.False(item.DownloadedVideoIsSameSource);
    }

    [Fact]
    public async Task ProcessBatch_VideoFailure_NeverFailsTheItem()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("track-1"));
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/audio.opus", sourceId: "vid-1"));
        var videos = new FakeMusicVideoDownloader
        {
            OnDownload = _ => MusicVideoDownloadResult.Failed("yt-dlp exploded"),
        };
        var processor = CreateProcessor(provider, downloadMusicVideos: true, videoDownloader: videos);

        await processor.ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
        Assert.Null(item.LastError);
        Assert.Null(item.DownloadedVideoFilePath);
    }

    [Fact]
    public async Task ProcessBatch_MusicVideosDisabled_NeverCallsVideoDownloader()
    {
        await using var db = CreateDbContext();
        db.WishlistItems.Add(MakePending("track-1"));
        await db.SaveChangesAsync();

        var videos = new FakeMusicVideoDownloader();
        var processor = CreateProcessor(
            new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/audio.opus", sourceId: "vid-1")),
            videoDownloader: videos);

        await processor.ProcessBatchAsync(db, Owner, default);

        Assert.Empty(videos.Calls);
    }

    [Fact]
    public async Task ProcessBatch_PerItemOptIn_OverridesDisabledServerFlag()
    {
        // The import dialog's "Also download the music video" choice wins over the global default.
        await using var db = CreateDbContext();
        var item = MakePending("track-1");
        item.DownloadMusicVideo = true;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var videos = new FakeMusicVideoDownloader
        {
            OnDownload = _ => MusicVideoDownloadResult.Ok("/downloads/videos/clip.mp4", "vid-1", null),
        };
        var processor = CreateProcessor(
            new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/audio.opus", sourceId: "vid-1")),
            videoDownloader: videos); // downloadMusicVideos stays false

        await processor.ProcessBatchAsync(db, Owner, default);

        Assert.Single(videos.Calls);
        var reloaded = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("/downloads/videos/clip.mp4", reloaded.DownloadedVideoFilePath);
    }

    [Fact]
    public async Task ProcessBatch_PerItemOptOut_OverridesEnabledServerFlag()
    {
        await using var db = CreateDbContext();
        var item = MakePending("track-1");
        item.DownloadMusicVideo = false;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var videos = new FakeMusicVideoDownloader();
        var processor = CreateProcessor(
            new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/audio.opus", sourceId: "vid-1")),
            downloadMusicVideos: true,
            videoDownloader: videos);

        await processor.ProcessBatchAsync(db, Owner, default);

        Assert.Empty(videos.Calls);
    }

    [Fact]
    public async Task ProcessBatch_AnotherLibrarysItem_IsNeverClaimedInFolderStorage()
    {
        // A folder-mode download is built into the library owner's destination tree, so nobody else's
        // request is fetched there, and nothing of theirs is: no audio, no video.
        await using var db = CreateDbContext();
        var item = MakePending("track-1");
        item.OwnerUserId = TestUsers.FriendId;
        item.DownloadMusicVideo = true;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var videos = new FakeMusicVideoDownloader
        {
            OnDownload = _ => MusicVideoDownloadResult.Ok("/downloads/videos/clip.mp4", "vid-1", null),
        };
        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/downloads/audio.opus", sourceId: "vid-1"));
        var processor = CreateProcessor(provider, downloadMusicVideos: true, videoDownloader: videos);

        var result = await processor.ProcessBatchAsync(db, TestUsers.FriendId, default);

        Assert.Equal((0, 0), result);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(videos.Calls);
        Assert.Equal(WishlistItemStatus.Pending, (await db.WishlistItems.IgnoreQueryFilters().SingleAsync()).Status);
    }

    [Fact]
    public async Task LinkDownloadedItems_SameSourceVideo_PromotesToReadyRow_KeepingExactOffset()
    {
        await using var db = CreateDbContext();
        var videoPath = MakeTempVideoFile();
        var song = AddSong(db, "/downloads/song.opus");
        var item = MakeLinkable(song.SourcePath, WishlistItemOrigin.UserRequested);
        item.DownloadedVideoFilePath = videoPath;
        item.DownloadedVideoYouTubeId = "vid-1";
        item.DownloadedVideoIsSameSource = true;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var channel = new MusicVideoChannel();
        await CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Missing()), videoChannel: channel)
            .LinkDownloadedItemsAsync(db, Owner, default);

        var row = await db.SongMusicVideos.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(song.Id, row.SongId);
        Assert.Equal(MusicVideoStatus.Ready, row.Status);
        Assert.Equal(MusicVideoSyncSource.SameSource, row.SyncSource);
        Assert.Equal(0, row.SyncOffsetMs);
        // The worker still visits the row (thumbnail ensure); its guard skips realignment for
        // SameSource so the exact offset survives.
        Assert.True(channel.Reader.TryRead(out var work));
        Assert.Equal(new MusicVideoWorkItem(song.Id, MusicVideoWorkKind.Align), work);
    }

    [Fact]
    public async Task LinkDownloadedItems_ForeignVideo_PromotesUnalignedAndEnqueuesAlignment()
    {
        await using var db = CreateDbContext();
        var videoPath = MakeTempVideoFile();
        var song = AddSong(db, "/downloads/song.flac");
        var item = MakeLinkable(song.SourcePath, WishlistItemOrigin.UserRequested);
        item.DownloadedVideoFilePath = videoPath;
        item.DownloadedVideoYouTubeId = "vid-2";
        item.DownloadedVideoIsSameSource = false;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var channel = new MusicVideoChannel();
        await CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Missing()), videoChannel: channel)
            .LinkDownloadedItemsAsync(db, Owner, default);

        var row = await db.SongMusicVideos.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(MusicVideoSyncSource.Unaligned, row.SyncSource);
        Assert.True(channel.Reader.TryRead(out var work));
        Assert.Equal(new MusicVideoWorkItem(song.Id, MusicVideoWorkKind.Align), work);
    }

    [Fact]
    public async Task LinkDownloadedItems_ExistingVideoRow_IsLeftAlone()
    {
        await using var db = CreateDbContext();
        var videoPath = MakeTempVideoFile();
        var song = AddSong(db, "/downloads/song.opus");
        db.SongMusicVideos.Add(new SongMusicVideo
        {
            SongId = song.Id,
            FilePath = "/existing/clip.mp4",
            Status = MusicVideoStatus.Ready,
            SyncSource = MusicVideoSyncSource.Manual,
            SyncOffsetMs = 1500,
            FetchedAtUtc = DateTime.UtcNow,
        });
        var item = MakeLinkable(song.SourcePath, WishlistItemOrigin.UserRequested);
        item.DownloadedVideoFilePath = videoPath;
        item.DownloadedVideoIsSameSource = true;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        await CreateProcessor(new FakeDownloadProvider(_ => DownloadResult.Missing()))
            .LinkDownloadedItemsAsync(db, Owner, default);

        var row = await db.SongMusicVideos.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("/existing/clip.mp4", row.FilePath);
        Assert.Equal(MusicVideoSyncSource.Manual, row.SyncSource);
        Assert.Equal(1500, row.SyncOffsetMs);
    }

    private string MakeTempVideoFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mh-wishdl-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(path, [0x00]);
        tempFiles.Add(path);
        return path;
    }

    private static SongMetadata AddSong(MusicHoarderDbContext db, string sourcePath)
    {
        var song = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = Path.GetExtension(sourcePath),
            FileSizeBytes = 1024,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
        };
        db.Songs.Add(song);
        db.SaveChanges();
        return song;
    }

    private static WishlistItem MakeLinkable(
        string downloadedFilePath, WishlistItemOrigin origin, string? spotifyTrackId = null) => new()
        {
            OwnerUserId = Owner,
            SpotifyTrackId = spotifyTrackId,
            Origin = origin,
            Title = "Title",
            Artist = "Artist",
            Album = "Album",
            DurationMs = 200_000,
            Status = WishlistItemStatus.Downloaded,
            DownloadedFilePath = downloadedFilePath,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };

    private static WishlistItem MakePending(string trackId) => new()
    {
        OwnerUserId = Owner,
        SpotifyTrackId = trackId,
        Title = "Title",
        Artist = "Artist",
        Album = "Album",
        DurationMs = 200_000,
        Status = WishlistItemStatus.Pending,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private static WishlistDownloadProcessor CreateProcessor(
        IDownloadProvider provider,
        int batchSize = 20,
        bool downloadMusicVideos = false,
        FakeMusicVideoDownloader? videoDownloader = null,
        MusicVideoChannel? videoChannel = null,
        FakeDownloadArtworkEmbedder? artworkEmbedder = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            DownloadDirectory = "/downloads",
            DownloadProvider = "fake",
            DownloadConcurrency = 2,
            WishlistDownloadBatchSize = batchSize,
            DownloadMusicVideos = downloadMusicVideos,
        });
        return new WishlistDownloadProcessor(
            [provider],
            new DownloadProgressTracker(),
            videoDownloader ?? new FakeMusicVideoDownloader(),
            videoChannel ?? new MusicVideoChannel(),
            artworkEmbedder ?? new FakeDownloadArtworkEmbedder(),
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

    private string CopyFixtureToTemp(string fixtureName)
    {
        var source = Path.Combine(FixtureDir, fixtureName);
        var dest = Path.Combine(
            Path.GetTempPath(),
            $"mh-wishdl-{Guid.NewGuid():N}{Path.GetExtension(fixtureName)}");
        File.Copy(source, dest, overwrite: true);
        tempFiles.Add(dest);
        return dest;
    }

    public void Dispose()
    {
        foreach (var f in tempFiles)
        {
            try { File.Delete(f); } catch { /* best effort */ }
        }
    }

    private sealed class FakeDownloadProvider(Func<DownloadRequest, DownloadResult> fn) : IDownloadProvider
    {
        private int _calls;
        public int Calls => _calls;

        public string Name => "fake";

        public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(fn(req));
        }
    }
}
