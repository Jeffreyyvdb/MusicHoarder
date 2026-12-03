using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// The video worker fetches for the library owner's songs only: work for another account's song is
/// settled instead of downloaded, and a restart neither retries it nor leaves it Fetching.
/// </summary>
public class MusicVideoBackgroundServiceTests
{
    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static SongMetadata Song(int id, Guid owner) => new()
    {
        Id = id,
        OwnerUserId = owner,
        SourcePath = $"/src/{id}.opus",
        FileName = $"{id}.opus",
        Extension = ".opus",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist",
        Title = "Title",
    };

    private static MusicVideoBackgroundService Worker(MusicHoarderDbContext db, MusicVideoChannel channel) =>
        new(new SingleContextScopeFactory(db), channel, downloader: null!, fileAnalyzer: null!, httpClientFactory: null!,
            NullLogger<MusicVideoBackgroundService>.Instance);

    [Fact]
    public async Task A_fetch_for_another_accounts_song_is_settled_without_a_download()
    {
        await using var db = NewContext();
        db.Songs.Add(Song(1, TestUsers.FriendId));
        db.SongMusicVideos.Add(new SongMusicVideo { SongId = 1, Status = MusicVideoStatus.Fetching });
        await db.SaveChangesAsync();
        var channel = new MusicVideoChannel();

        await Worker(db, channel).ProcessAsync(db, alignment: null!, new MusicVideoWorkItem(1, MusicVideoWorkKind.Fetch), default);

        var row = await db.SongMusicVideos.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(MusicVideoStatus.Failed, row.Status);
        Assert.NotNull(row.LastError);
    }

    [Fact]
    public async Task A_restart_requeues_the_library_owners_fetch_and_settles_another_accounts()
    {
        await using var db = NewContext();
        db.Songs.AddRange(Song(1, WellKnownUsers.OwnerId), Song(2, TestUsers.FriendId));
        db.SongMusicVideos.AddRange(
            new SongMusicVideo { SongId = 1, Status = MusicVideoStatus.Fetching, YouTubeVideoId = "dQw4w9WgXcQ" },
            new SongMusicVideo { SongId = 2, Status = MusicVideoStatus.Fetching, YouTubeVideoId = "aaaaaaaaaaa" });
        await db.SaveChangesAsync();
        var channel = new MusicVideoChannel();

        await Worker(db, channel).ResetStaleFetchingAsync(default);

        Assert.True(channel.Reader.TryRead(out var work));
        Assert.Equal(1, work.SongId);
        Assert.False(channel.Reader.TryRead(out _));
        var rows = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(v => v.SongId);
        Assert.Equal(MusicVideoStatus.Fetching, rows[1].Status);
        Assert.Equal(MusicVideoStatus.Failed, rows[2].Status);
    }

    [Fact]
    public async Task Startup_queues_measurements_only_for_live_library_owner_videos()
    {
        await using var db = NewContext();
        var deletedOwner = Song(3, WellKnownUsers.OwnerId);
        deletedOwner.SoftDelete();
        db.Songs.AddRange(Song(1, WellKnownUsers.OwnerId), Song(2, TestUsers.FriendId), deletedOwner);
        db.SongMusicVideos.AddRange(
            new SongMusicVideo { SongId = 1, Status = MusicVideoStatus.Ready, FilePath = "/v/1.mp4" },
            new SongMusicVideo { SongId = 2, Status = MusicVideoStatus.Ready, FilePath = "/v/2.mp4" },
            new SongMusicVideo { SongId = 3, Status = MusicVideoStatus.Ready, FilePath = "/v/3.mp4" });
        await db.SaveChangesAsync();
        var channel = new MusicVideoChannel();

        await Worker(db, channel).EnqueueUnmeasuredAsync(default);

        Assert.True(channel.Reader.TryRead(out var work));
        Assert.Equal(new MusicVideoWorkItem(1, MusicVideoWorkKind.Measure), work);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Prefetch_start_gate_ignores_non_owner_videos_and_counts_soft_deleted_owner_videos()
    {
        await using var db = NewContext();
        db.Songs.Add(Song(1, TestUsers.FriendId));
        db.SongMusicVideos.Add(new SongMusicVideo { SongId = 1, Status = MusicVideoStatus.Ready, FilePath = "/v/1.mp4" });
        await db.SaveChangesAsync();

        Assert.False(await MusicVideoPrefetchScope.HasStartedAsync(db, autoDownload: false, default));

        var deletedOwner = Song(2, WellKnownUsers.OwnerId);
        deletedOwner.SoftDelete();
        db.Songs.Add(deletedOwner);
        db.SongMusicVideos.Add(new SongMusicVideo { SongId = 2, Status = MusicVideoStatus.Ready, FilePath = "/v/2.mp4" });
        await db.SaveChangesAsync();

        Assert.True(await MusicVideoPrefetchScope.HasStartedAsync(db, autoDownload: false, default));
    }

    private sealed class SingleContextScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(new Provider(db));

        private sealed class Scope(IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = provider;
            public void Dispose() { }
        }

        private sealed class Provider(MusicHoarderDbContext db) : IServiceProvider
        {
            public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
        }
    }
}
