using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Persistence;
using static MusicHoarder.Api.Tests.Download.AlbumCompletionSweepTests;

namespace MusicHoarder.Api.Tests.Download;

public class AlbumCompletionSweepPerformanceTests
{
    [Fact]
    public void QueryDueAlbums_TranslatesToSqlUsingIndexedKeysWithoutCanonicalTracks()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var sql = AlbumCompletionSweep
            .QueryDueAlbums(db, WellKnownUsers.OwnerId, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc))
            .ToQueryString();

        Assert.Contains("\"CanonicalAlbums\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"AlbumCompletionStates\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"Songs\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedArtistKey\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedAlbumKey\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"FetchedAtUtc\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"LastSweptAtUtc\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"NextSweepAfterUtc\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"CanonicalAlbumTracks\"", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Idle_LibraryEmpty_FastPathsWithoutTrackingAnyEntities()
    {
        await using var db = NewContext();
        // Unrelated catalog row should not be touched or tracked when the owner's library is empty.
        AddCanonicalAlbum(db, "Daft Punk", "Discovery", "One", "Two", "Three");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(AlbumCompletionSweepResult.IdleLibraryEmpty, result.IdleReason);
        Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbum>());
        Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbumTrack>());
        Assert.Empty(db.ChangeTracker.Entries<AlbumCompletionState>());
    }

    [Fact]
    public async Task Idle_NoCanonicalAlbums_FastPathsForUnmatchedAndUnfetchedLibraries()
    {
        // Case 1: Owner has live songs, none matched yet.
        {
            await using var db = NewContext();
            AddCanonicalAlbum(db, "Daft Punk", "Discovery", "One", "Two");
            var pending = Song("/src/one.mp3", "Daft Punk", "Discovery", "One", 1);
            pending.EnrichmentStatus = EnrichmentStatus.Pending;
            db.Songs.Add(pending);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

            Assert.Equal(AlbumCompletionSweepResult.IdleNoCanonicalAlbums, result.IdleReason);
            Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbum>());
            Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbumTrack>());
            Assert.Empty(db.ChangeTracker.Entries<AlbumCompletionState>());
        }

        // Case 2: Owner has matched songs, canonical album exists but is not Fetched yet.
        {
            await using var db = NewContext();
            var canonical = AddCanonicalAlbum(db, "Daft Punk", "Discovery", "One", "Two");
            canonical.Status = CanonicalAlbumStatus.Pending;
            db.Songs.Add(Song("/src/one.mp3", "Daft Punk", "Discovery", "One", 1));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

            Assert.Equal(AlbumCompletionSweepResult.IdleNoCanonicalAlbums, result.IdleReason);
            Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbum>());
            Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbumTrack>());
            Assert.Empty(db.ChangeTracker.Entries<AlbumCompletionState>());
        }
    }

    [Fact]
    public async Task Idle_NoCandidates_FastPathsWithConstantQueryCountAndZeroTrackedEntities()
    {
        var small = await RunIdlePassAndCountQueriesAsync(albumCount: 25);
        var large = await RunIdlePassAndCountQueriesAsync(albumCount: 250);

        Assert.Equal(AlbumCompletionSweepResult.IdleNoCandidates, small.Result.IdleReason);
        Assert.Equal(AlbumCompletionSweepResult.IdleNoCandidates, large.Result.IdleReason);
        Assert.Equal(4, small.Queries.Count);
        Assert.Equal(small.Queries.Count, large.Queries.Count);
        Assert.Equal(0, small.TrackedEntities);
        Assert.Equal(0, large.TrackedEntities);

        foreach (var query in small.Queries.Concat(large.Queries))
        {
            Assert.DoesNotContain(nameof(CanonicalAlbumTrack), query, StringComparison.Ordinal);
            Assert.DoesNotContain(nameof(SpotifyTrackLibraryMatch), query, StringComparison.Ordinal);
            Assert.DoesNotContain(nameof(WishlistSource), query, StringComparison.Ordinal);
            Assert.DoesNotContain(nameof(WishlistSourceTrack), query, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Active_UnmatchedFileInDueAlbum_PreservesOwnedTrackMatchingAndOwnedCountOrdering()
    {
        await using var db = NewContext();
        // Album A: 2 matched owned songs (total 2).
        AddCanonicalAlbum(db, "Artist A", "Album A", "Track 1", "Track 2", "Track 3", "Track 4");
        db.Songs.Add(Song("/src/a1.mp3", "Artist A", "Album A", "Track 1", 1));
        db.Songs.Add(Song("/src/a2.mp3", "Artist A", "Album A", "Track 2", 2));

        // Album B: 1 matched + 2 unmatched live files (total 3) — must outrank Album A and
        // treat the unmatched files as owned so only Track 4 is queued.
        AddCanonicalAlbum(db, "Artist B", "Album B", "Track 1", "Track 2", "Track 3", "Track 4");
        db.Songs.Add(Song("/src/b1.mp3", "Artist B", "Album B", "Track 1", 1));
        var b2 = Song("/src/b2.mp3", "Artist B", "Album B", "Track 2", 2);
        b2.EnrichmentStatus = EnrichmentStatus.Pending;
        var b3 = Song("/src/b3.mp3", "Artist B", "Album B", "Track 3", 3);
        b3.EnrichmentStatus = EnrichmentStatus.NeedsReview;
        db.Songs.AddRange(b2, b3);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await CreateSweep(db, configure: o => o.AlbumCompletionAlbumsPerSweep = 1)
            .SweepAsync(CancellationToken.None);

        Assert.Null(result.IdleReason);
        Assert.Equal(1, result.AlbumsExamined);
        Assert.Equal(1, result.TracksQueued);

        var queued = await db.WishlistItems.IgnoreQueryFilters()
            .Where(w => w.Origin == WishlistItemOrigin.AlbumCompletion)
            .SingleAsync();
        Assert.Equal("Album B", queued.Album);
        Assert.Equal("Track 4", queued.Title);
    }

    [Fact]
    public async Task Active_MoreDueAlbumsThanCap_HydratesOnlySelectedBatchAndNeverTracksCanonicalEntities()
    {
        const int totalAlbums = 20;
        const int cap = 3;

        await using var db = NewContext();
        var now = DateTime.UtcNow;
        var canonicals = new List<CanonicalAlbum>(totalAlbums);
        for (var i = 0; i < totalAlbums; i++)
        {
            var artist = $"Artist {i:D2}";
            var album = $"Album {i:D2}";
            var canonical = AddCanonicalAlbum(db, artist, album, "T1", "T2", "T3", "T4", "T5");
            canonical.FetchedAtUtc = now.AddMinutes(-1);
            canonicals.Add(canonical);

            // Give the last 3 albums more owned tracks so they should be selected first.
            var ownedTracks = i >= totalAlbums - cap ? 3 : 1;
            for (var t = 1; t <= ownedTracks; t++)
                db.Songs.Add(Song($"/src/{i}_{t}.mp3", artist, album, $"T{t}", t));
        }
        await db.SaveChangesAsync();

        // Give every album an expired revisit marker so all 20 are due and have existing states.
        foreach (var canonical in canonicals)
        {
            db.AlbumCompletionStates.Add(new AlbumCompletionState
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                CanonicalAlbumId = canonical.Id,
                Status = AlbumCompletionStatus.Filled,
                LastSweptAtUtc = now.AddDays(-10),
                NextSweepAfterUtc = now.AddDays(-1),
                CreatedAtUtc = now.AddDays(-10),
                UpdatedAtUtc = now.AddDays(-10),
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await CreateSweep(db, configure: o => o.AlbumCompletionAlbumsPerSweep = cap)
            .SweepAsync(CancellationToken.None);

        Assert.Null(result.IdleReason);
        Assert.Equal(cap, result.AlbumsExamined);
        Assert.Equal(cap * 2, result.TracksQueued);
        // CanonicalAlbum and CanonicalAlbumTrack must never be tracked by the sweep.
        Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbum>());
        Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbumTrack>());
        // Only the selected batch's AlbumCompletionState rows should be tracked.
        var trackedStateIds = db.ChangeTracker.Entries<AlbumCompletionState>()
            .Select(e => e.Entity.CanonicalAlbumId)
            .OrderBy(id => id)
            .ToArray();
        var expectedIds = canonicals.Skip(totalAlbums - cap).Select(c => c.Id).OrderBy(id => id).ToArray();
        Assert.Equal(expectedIds, trackedStateIds);
    }

    [Fact]
    public async Task ScopedSpotifySaveDates_MatchesFullLoadSemantics_ForMovedAndLikedSongs()
    {
        await using var db = NewContext();
        var now = DateTime.UtcNow;

        var playlistSource = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.Playlist,
            Name = "Discover Weekly",
            TracksRecordedAtUtc = now,
        };
        var likedSource = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
            TracksRecordedAtUtc = now,
        };
        db.WishlistSources.AddRange(playlistSource, likedSource);

        var movedSong = Song("/downloads/moved.mp3", "Artist", "Album", "Moved", 1);
        movedSong.SpotifyId = "sp-moved-song";
        var playlistOnlySong = Song("/downloads/pl.mp3", "Artist", "Album", "PlaylistOnly", 2);
        var unrelatedSong = Song("/downloads/other.mp3", "Other", "OtherAlbum", "Other", 1);
        unrelatedSong.SpotifyId = "sp-unrelated";
        db.Songs.AddRange(movedSong, playlistOnlySong, unrelatedSong);
        await db.SaveChangesAsync();

        var movedItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSourceId = playlistSource.Id,
            Title = "Moved",
            Artist = "Artist",
            SpotifyTrackId = "sp-moved-item",
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = movedSong.Id,
            CreatedAtUtc = now.AddDays(-5),
            UpdatedAtUtc = now.AddDays(-5),
        };
        var playlistOnlyItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSourceId = playlistSource.Id,
            Title = "PlaylistOnly",
            Artist = "Artist",
            SpotifyTrackId = "sp-pl-only",
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = playlistOnlySong.Id,
            CreatedAtUtc = now.AddDays(-5),
            UpdatedAtUtc = now.AddDays(-5),
        };
        var unrelatedItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSourceId = likedSource.Id,
            Title = "Other",
            Artist = "Other",
            SpotifyTrackId = "sp-unrelated",
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = unrelatedSong.Id,
            CreatedAtUtc = now.AddDays(-5),
            UpdatedAtUtc = now.AddDays(-5),
        };
        db.WishlistItems.AddRange(movedItem, playlistOnlyItem, unrelatedItem);
        await db.SaveChangesAsync();

        // movedItem was dropped from playlistSource and is now listed in likedSource.
        db.WishlistSourceTracks.Add(new WishlistSourceTrack
        {
            WishlistSourceId = likedSource.Id,
            WishlistItemId = movedItem.Id,
            Position = 0,
        });
        db.WishlistSourceTracks.Add(new WishlistSourceTrack
        {
            WishlistSourceId = playlistSource.Id,
            WishlistItemId = playlistOnlyItem.Id,
            Position = 0,
        });

        var likedAt = now.AddDays(-2);
        db.SpotifyTrackLibraryMatches.AddRange(
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = "sp-moved-item",
                Source = SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyAddedAtUtc = likedAt,
                UpdatedAtUtc = now,
            },
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = "sp-unrelated",
                MatchedSongId = unrelatedSong.Id,
                Source = SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyAddedAtUtc = likedAt,
                UpdatedAtUtc = now,
            });
        await db.SaveChangesAsync();

        var full = await SpotifySaveDates.LoadAsync(db, CancellationToken.None, allTenants: true);
        var scoped = await SpotifySaveDates.LoadForOwnerSongsAsync(
            db,
            WellKnownUsers.OwnerId,
            [movedSong.Id, playlistOnlySong.Id],
            [movedSong.SpotifyId, playlistOnlySong.SpotifyId],
            CancellationToken.None);

        Assert.Equal(full.LinkFor(movedSong.Id), scoped.LinkFor(movedSong.Id));
        Assert.Equal(WishlistSourceType.LikedSongs, scoped.LinkFor(movedSong.Id)?.SourceType);
        Assert.Equal(full.LinkFor(playlistOnlySong.Id), scoped.LinkFor(playlistOnlySong.Id));
        Assert.Equal(WishlistSourceType.Playlist, scoped.LinkFor(playlistOnlySong.Id)?.SourceType);
        Assert.Equal(
            full.SaveDateFor(movedSong.Id, movedSong.SpotifyId, linkAdded: null),
            scoped.SaveDateFor(movedSong.Id, movedSong.SpotifyId, linkAdded: null));
        // Unrelated songs outside the scoped set should not be loaded.
        Assert.Null(scoped.LinkFor(unrelatedSong.Id));
    }

    [PostgresFact]
    public async Task Postgres_IdleSweep_ExecutesConstantCountQueries_WithoutTracksOrSpotifySaveDates()
    {
        var small = await RunPostgresIdleSweepAsync(albumCount: 25);
        var large = await RunPostgresIdleSweepAsync(albumCount: 150);

        Assert.Equal(AlbumCompletionSweepResult.IdleNoCandidates, small.Result.IdleReason);
        Assert.Equal(AlbumCompletionSweepResult.IdleNoCandidates, large.Result.IdleReason);
        Assert.Equal(small.Queries.Count, large.Queries.Count);

        foreach (var sql in small.Queries.Concat(large.Queries))
        {
            Assert.DoesNotContain("\"CanonicalAlbumTracks\"", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"SpotifyTrackLibraryMatches\"", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"WishlistSources\"", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"WishlistSourceTracks\"", sql, StringComparison.Ordinal);
        }
    }

    [PostgresFact]
    public async Task Postgres_ActiveSweep_HydratesCanonicalTracksAndCompletionStatesOnlyForSelectedBatch()
    {
        const int totalAlbums = 15;
        const int cap = 3;

        await using var pg = await PostgresTestDatabase.CreateAsync();
        var now = DateTime.UtcNow;

        var canonicalIds = new List<int>(totalAlbums);
        await using (var seed = pg.NewContext())
        {
            for (var i = 0; i < totalAlbums; i++)
            {
                var artist = $"PG Artist {i:D2}";
                var album = $"PG Album {i:D2}";
                var canonical = AddCanonicalAlbum(seed, artist, album, "T1", "T2", "T3", "T4");
                canonical.FetchedAtUtc = now.AddMinutes(-1);
                seed.Songs.Add(Song($"/src/pg_{i}_1.mp3", artist, album, "T1", 1));
                if (i >= totalAlbums - cap)
                    seed.Songs.Add(Song($"/src/pg_{i}_2.mp3", artist, album, "T2", 2));
            }
            await seed.SaveChangesAsync();
            canonicalIds.AddRange(await seed.CanonicalAlbums.OrderBy(a => a.Id).Select(a => a.Id).ToListAsync());

            foreach (var id in canonicalIds)
            {
                seed.AlbumCompletionStates.Add(new AlbumCompletionState
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    CanonicalAlbumId = id,
                    Status = AlbumCompletionStatus.Filled,
                    LastSweptAtUtc = now.AddDays(-10),
                    NextSweepAfterUtc = now.AddDays(-1),
                    CreatedAtUtc = now.AddDays(-10),
                    UpdatedAtUtc = now.AddDays(-10),
                });
            }
            await seed.SaveChangesAsync();
        }

        var interceptor = new SqlQueryCaptureInterceptor();
        await using var db = pg.NewContext(null, interceptor);

        var result = await CreateSweep(db, configure: o => o.AlbumCompletionAlbumsPerSweep = cap)
            .SweepAsync(CancellationToken.None);

        Assert.Null(result.IdleReason);
        Assert.Equal(cap, result.AlbumsExamined);
        Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbum>());
        Assert.Empty(db.ChangeTracker.Entries<CanonicalAlbumTrack>());
        Assert.Equal(cap, db.ChangeTracker.Entries<AlbumCompletionState>().Count());

        var trackQueries = interceptor.SelectQueries
            .Where(sql => sql.Contains("\"CanonicalAlbumTracks\"", StringComparison.Ordinal))
            .ToList();
        Assert.Single(trackQueries);
    }

    // Shared across calls so EF Core reuses a single internal service provider for logged InMemory
    // contexts rather than creating a new one per test invocation.
    private static readonly InMemoryDatabaseRoot SharedInMemoryRoot = new();
    private static readonly IMemoryCache SharedNoCompiledQueryCache = new NoCompiledQueryCache();

    private static async Task<(AlbumCompletionSweepResult Result, List<string> Queries, int TrackedEntities)>
        RunIdlePassAndCountQueriesAsync(int albumCount)
    {
        var dbName = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;

        await using (var seed = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(dbName, SharedInMemoryRoot)
                .Options))
        {
            var canonicals = new List<CanonicalAlbum>(albumCount);
            for (var i = 0; i < albumCount; i++)
            {
                var artist = $"Artist {i:D3}";
                var album = $"Album {i:D3}";
                var canonical = AddCanonicalAlbum(seed, artist, album, "One", "Two", "Three", "Four");
                canonical.FetchedAtUtc = now.AddDays(-5);
                canonicals.Add(canonical);
                seed.Songs.Add(Song($"/src/{i}.mp3", artist, album, "One", 1));
            }
            await seed.SaveChangesAsync();

            foreach (var canonical in canonicals)
            {
                seed.AlbumCompletionStates.Add(new AlbumCompletionState
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    CanonicalAlbumId = canonical.Id,
                    Status = AlbumCompletionStatus.Filled,
                    LastSweptAtUtc = now.AddDays(-1),
                    NextSweepAfterUtc = now.AddDays(7),
                    CreatedAtUtc = now.AddDays(-1),
                    UpdatedAtUtc = now.AddDays(-1),
                });
            }
            await seed.SaveChangesAsync();
        }

        var queries = new List<string>();
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, SharedInMemoryRoot)
            .UseMemoryCache(SharedNoCompiledQueryCache)
            .LogTo(message => queries.Add(message), [CoreEventId.QueryExecutionPlanned])
            .Options;

        await using var db = new MusicHoarderDbContext(options);
        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);
        var tracked = db.ChangeTracker.Entries().Count();
        return (result, queries, tracked);
    }

    // Bypass EF Core's compiled-query cache (while still caching the model) so InMemory LogTo
    // emits CoreEventId.QueryExecutionPlanned on every query execution, not only on first compile.
    private sealed class NoCompiledQueryCache : IMemoryCache
    {
        private readonly MemoryCache _inner = new(new MemoryCacheOptions());

        public ICacheEntry CreateEntry(object key) => _inner.CreateEntry(key);
        public void Dispose() => _inner.Dispose();
        public void Remove(object key) => _inner.Remove(key);

        public bool TryGetValue(object key, out object? value)
        {
            if (key.GetType().Name.Contains("CompiledQueryCacheKey", StringComparison.Ordinal))
            {
                value = null;
                return false;
            }
            return _inner.TryGetValue(key, out value);
        }
    }

    private static async Task<(AlbumCompletionSweepResult Result, List<string> Queries)>
        RunPostgresIdleSweepAsync(int albumCount)
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        var now = DateTime.UtcNow;

        await using (var seed = pg.NewContext())
        {
            var canonicals = new List<CanonicalAlbum>(albumCount);
            for (var i = 0; i < albumCount; i++)
            {
                var artist = $"Idle Artist {i:D3}";
                var album = $"Idle Album {i:D3}";
                var canonical = AddCanonicalAlbum(seed, artist, album, "One", "Two", "Three", "Four");
                canonical.FetchedAtUtc = now.AddDays(-5);
                canonicals.Add(canonical);
                seed.Songs.Add(Song($"/src/idle_{i}.mp3", artist, album, "One", 1));
            }
            await seed.SaveChangesAsync();

            foreach (var canonical in canonicals)
            {
                seed.AlbumCompletionStates.Add(new AlbumCompletionState
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    CanonicalAlbumId = canonical.Id,
                    Status = AlbumCompletionStatus.Filled,
                    LastSweptAtUtc = now.AddDays(-1),
                    NextSweepAfterUtc = now.AddDays(7),
                    CreatedAtUtc = now.AddDays(-1),
                    UpdatedAtUtc = now.AddDays(-1),
                });
            }
            await seed.SaveChangesAsync();
        }

        var interceptor = new SqlQueryCaptureInterceptor();
        await using var db = pg.NewContext(null, interceptor);
        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);
        return (result, interceptor.SelectQueries.ToList());
    }

    private sealed class SqlQueryCaptureInterceptor : DbCommandInterceptor
    {
        public List<string> SelectQueries { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            SelectQueries.Add(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            SelectQueries.Add(command.CommandText);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }
}
