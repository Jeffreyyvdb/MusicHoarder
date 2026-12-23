using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Navidrome;

/// <summary>
/// Verifies that <see cref="NavidromeLikeReconciler"/> executes set-based <c>ExecuteUpdateAsync</c>
/// statements on PostgreSQL without materializing tracked <see cref="SongMetadata"/> entities.
/// </summary>
public class NavidromeLikeReconcilerPostgresTests
{
    private const string SourceDir = "/music/source";
    private const string DestDir = "/music/destination";
    private const string TargetKey = "http://navidrome:4533|bob";

    [PostgresFact]
    public async Task ReconcileAllAsync_UsesExecuteUpdateWithoutLoadingTrackedEntities()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();

        var existingLikedAt = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        int pullLikeId, pullUnlikeId, pushStarId, pushUnstarId, switchedBaseOnlyId;

        await using (var seedDb = database.NewContext())
        {
            var pullLike = Song("pull-like.flac", "Pull Like", likedAt: null, mergeBase: null, mergeTarget: null);
            var pullUnlike = Song("pull-unlike.flac", "Pull Unlike", likedAt: existingLikedAt, mergeBase: true, mergeTarget: TargetKey);
            var pushStar = Song("push-star.flac", "Push Star", likedAt: existingLikedAt, mergeBase: null, mergeTarget: null);
            var pushUnstar = Song("push-unstar.flac", "Push Unstar", likedAt: null, mergeBase: true, mergeTarget: TargetKey);
            var switchedBaseOnly = Song("switched.flac", "Switched", likedAt: null, mergeBase: false, mergeTarget: "http://navidrome:4533|alice");
            switchedBaseOnly.NavidromeSongId = "old-alice-id";

            seedDb.Songs.AddRange(pullLike, pullUnlike, pushStar, pushUnstar, switchedBaseOnly);
            await seedDb.SaveChangesAsync();

            pullLikeId = pullLike.Id;
            pullUnlikeId = pullUnlike.Id;
            pushStarId = pushStar.Id;
            pushUnstarId = pushUnstar.Id;
            switchedBaseOnlyId = switchedBaseOnly.Id;
        }

        var client = new SimpleFakeClient
        {
            All =
            [
                new NavidromeSong("nav-pull-like", "Pull Like", "Artist", null, "pull-like.flac", null, 200, null),
                new NavidromeSong("nav-pull-unlike", "Pull Unlike", "Artist", null, "pull-unlike.flac", null, 200, null),
                new NavidromeSong("nav-push-star", "Push Star", "Artist", null, "push-star.flac", null, 200, null),
                new NavidromeSong("nav-push-unstar", "Push Unstar", "Artist", null, "push-unstar.flac", null, 200, null),
                new NavidromeSong("nav-switched", "Switched", "Artist", null, "switched.flac", null, 200, null),
            ],
            Starred = { "nav-pull-like", "nav-push-unstar" },
        };

        await using (var db = database.NewContext())
        {
            var reconciler = CreateReconciler(db, client);
            var summary = await reconciler.ReconcileAllAsync(default);

            Assert.Equal(2, summary.Pulled);
            Assert.Equal(1, summary.Starred);
            Assert.Equal(1, summary.Unstarred);
            // Zero tracked SongMetadata entities materialized into EF change tracking.
            Assert.Empty(db.ChangeTracker.Entries<SongMetadata>());
        }

        await using (var verifyDb = database.NewContext())
        {
            var byId = await verifyDb.Songs.AsNoTracking().ToDictionaryAsync(s => s.Id);

            Assert.NotNull(byId[pullLikeId].LikedAtUtc);
            Assert.True(byId[pullLikeId].LikeLastSyncedValue);
            Assert.Equal(TargetKey, byId[pullLikeId].LikeLastSyncedTarget);

            Assert.Null(byId[pullUnlikeId].LikedAtUtc);
            Assert.False(byId[pullUnlikeId].LikeLastSyncedValue);
            Assert.Equal(TargetKey, byId[pullUnlikeId].LikeLastSyncedTarget);

            Assert.Equal(existingLikedAt, byId[pushStarId].LikedAtUtc);
            Assert.True(byId[pushStarId].LikeLastSyncedValue);
            Assert.Equal(TargetKey, byId[pushStarId].LikeLastSyncedTarget);
            Assert.Equal("nav-push-star", byId[pushStarId].NavidromeSongId);

            Assert.Null(byId[pushUnstarId].LikedAtUtc);
            Assert.False(byId[pushUnstarId].LikeLastSyncedValue);
            Assert.Equal(TargetKey, byId[pushUnstarId].LikeLastSyncedTarget);

            Assert.Null(byId[switchedBaseOnlyId].LikedAtUtc);
            Assert.False(byId[switchedBaseOnlyId].LikeLastSyncedValue);
            Assert.Equal(TargetKey, byId[switchedBaseOnlyId].LikeLastSyncedTarget);
            Assert.Null(byId[switchedBaseOnlyId].NavidromeSongId);
        }
    }

    [PostgresFact]
    public async Task PushSongAsync_UsesNoTrackingAndExecuteUpdateWithoutLoadingTrackedEntities()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();

        int songId;
        await using (var seedDb = database.NewContext())
        {
            var song = Song("push-one.flac", "Title", likedAt: DateTime.UtcNow, mergeBase: null, mergeTarget: null);
            seedDb.Songs.Add(song);
            await seedDb.SaveChangesAsync();
            songId = song.Id;
        }

        var client = new SimpleFakeClient
        {
            All =
            [
                new NavidromeSong("nav-copy-1", "Title", "Artist", null, "push-one.flac", null, 200, null),
                new NavidromeSong("nav-copy-2", "Title", "Artist", null, "push-one.flac", null, 200, null),
            ],
        };

        await using (var db = database.NewContext())
        {
            var reconciler = CreateReconciler(db, client);
            await reconciler.PushSongAsync(songId, default);

            Assert.Empty(db.ChangeTracker.Entries<SongMetadata>());
        }

        await using (var verifyDb = database.NewContext())
        {
            var updated = await verifyDb.Songs.AsNoTracking().SingleAsync(s => s.Id == songId);
            Assert.True(updated.LikeLastSyncedValue);
            Assert.Equal(TargetKey, updated.LikeLastSyncedTarget);
            Assert.Equal("nav-copy-1", updated.NavidromeSongId);
        }
    }

    private static NavidromeLikeReconciler CreateReconciler(MusicHoarderDbContext db, INavidromeClient client)
    {
        var nav = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://navidrome:4533",
            Username = "bob",
            Password = "pw",
        };
        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        return new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            new StaticMonitor<NavidromeOptions>(nav),
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);
    }

    private static SongMetadata Song(string destRel, string title, DateTime? likedAt, bool? mergeBase, string? mergeTarget) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"{SourceDir}/{destRel}",
        DestinationPath = $"{DestDir}/{destRel}",
        FileSizeBytes = 1000,
        FileName = Path.GetFileName(destRel),
        Extension = ".flac",
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist",
        Title = title,
        DurationSeconds = 200,
        LikedAtUtc = likedAt,
        LikeLastSyncedValue = mergeBase,
        LikeLastSyncedTarget = mergeTarget,
        LibraryBuildStatus = LibraryBuildStatus.Done,
    };

    private sealed class SimpleFakeClient : INavidromeClient
    {
        public List<NavidromeSong> All { get; init; } = [];
        public HashSet<string> Starred { get; init; } = [];

        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<NavidromeSong>> GetStarredSongsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<NavidromeSong>>(All.Where(s => Starred.Contains(s.Id)).ToList());
        public Task<IReadOnlyList<NavidromeSong>> SearchSongsAsync(string query, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<NavidromeSong>>(All);
        public Task StarAsync(string songId, CancellationToken ct) { Starred.Add(songId); return Task.CompletedTask; }
        public Task UnstarAsync(string songId, CancellationToken ct) { Starred.Remove(songId); return Task.CompletedTask; }
        public Task StarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct)
        {
            foreach (var id in songIds) Starred.Add(id);
            return Task.CompletedTask;
        }
        public Task UnstarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct)
        {
            foreach (var id in songIds) Starred.Remove(id);
            return Task.CompletedTask;
        }
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
