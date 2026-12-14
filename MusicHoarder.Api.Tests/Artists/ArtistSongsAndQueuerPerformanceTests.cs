using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Persistence;
using static MusicHoarder.Api.Tests.Artists.ArtistTestKit;

namespace MusicHoarder.Api.Tests.Artists;

public class ArtistSongsAndQueuerPerformanceTests
{
    [Fact]
    public void ArtistSongs_Query_FiltersByNormalizedArtistKeyAndNormalizedArtistCreditsInSql()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var sql = ArtistSongs.Query(
            db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == Owner), "beyonce").ToQueryString();

        Assert.Contains("\"NormalizedArtistKey\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedArtistCredits\"", sql, StringComparison.Ordinal);
        Assert.Contains("@>", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArtistSongs_LoadAsync_MatchesPrimaryAndMultiArtistCredits_WithDiacriticsAndPunctuation()
    {
        await using var db = NewContext();
        var primary = Song("Halo", "I Am... Sasha Fierce", albumArtist: "Beyoncé", artists: "Beyoncé");
        var featured = Song("Telephone", "The Fame Monster", albumArtist: "Lady Gaga", artists: "Lady Gaga; Beyoncé");
        var punctuation = Song("Thunderstruck", "The Razors Edge", albumArtist: "AC/DC", artists: "AC/DC");
        var punctuationFeatured = Song("Collab", "Mixtape", albumArtist: "Other", artists: "Other; AC/DC");
        var deleted = Song("Deleted", "Album", albumArtist: "Beyoncé", artists: "Beyoncé");
        deleted.DeletedAtUtc = DateTime.UtcNow;
        var synthetic = Song("Synthetic", "Album", albumArtist: "Beyoncé", artists: "Beyoncé");
        synthetic.IsSynthetic = true;
        var duplicate = Song("Duplicate", "Album", albumArtist: "Beyoncé", artists: "Beyoncé");
        duplicate.IsDuplicate = true;
        var unrelated = Song("Around the World", "Homework", albumArtist: "Daft Punk", artists: "Daft Punk");

        db.Songs.AddRange(primary, featured, punctuation, punctuationFeatured, deleted, synthetic, duplicate, unrelated);
        await db.SaveChangesAsync();

        var beyonce = await ArtistSongs.LoadAsync(db.Songs, "Beyonce", default);
        Assert.Equal(["Halo", "Telephone"], beyonce.Select(s => s.Title!).Order(StringComparer.Ordinal).ToArray());

        var acdc = await ArtistSongs.LoadAsync(db.Songs, "ACDC", default);
        Assert.Equal(["Collab", "Thunderstruck"], acdc.Select(s => s.Title!).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task NormalizedArtistCredits_UpdatesWhenArtistsMutates()
    {
        await using var db = NewContext();
        var song = Song("Track", "Album", albumArtist: "Main Artist", artists: "Main Artist");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        Assert.Equal(["main artist"], song.NormalizedArtistCredits!);

        song.Artists = "Main Artist; Beyoncé; AC/DC; Beyoncé";
        await db.SaveChangesAsync();

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Equal(["main artist", "beyonce", "acdc"], saved.NormalizedArtistCredits!);
    }

    [Fact]
    public async Task StartupBackfill_PopulatesNullNormalizedArtistCredits_IsIdempotent_AndDoesNotTriggerRebuilds()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var interceptor = new RebuildOnMetadataChangeInterceptor(
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/s",
                DestinationDirectory = "/d",
                AutoStartPipeline = true,
            }));

        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(interceptor)
            .Options;

        await using (var seed = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options))
        {
            var songs = new[]
            {
                Song("Track 1", "Album 1", albumArtist: "Lady Gaga", artists: "Lady Gaga; Beyoncé"),
                Song("Track 2", "Album 2", albumArtist: "AC/DC", artists: "AC/DC"),
                Song("Track 3", "Album 3", albumArtist: "Daft Punk", artists: null),
            };
            foreach (var s in songs)
            {
                s.LibraryBuildStatus = LibraryBuildStatus.Done;
                s.DestinationPath = $"/d{s.SourcePath}";
                seed.Songs.Add(s);
                seed.Entry(s).Property(x => x.NormalizedArtistCredits).CurrentValue = null;
            }
            await seed.SaveChangesAsync();
        }

        await using (var db = new MusicHoarderDbContext(options))
        {
            var firstPass = await SongNormalizedAlbumKeysBackfill.BackfillAsync(db, batchSize: 2);
            Assert.Equal(3, firstPass);

            var secondPass = await SongNormalizedAlbumKeysBackfill.BackfillAsync(db, batchSize: 2);
            Assert.Equal(0, secondPass);
        }

        await using (var verify = new MusicHoarderDbContext(options))
        {
            var songs = await verify.Songs.OrderBy(s => s.Title).ToListAsync();
            Assert.Equal(["lady gaga", "beyonce"], songs[0].NormalizedArtistCredits!);
            Assert.Equal(["acdc"], songs[1].NormalizedArtistCredits!);
            Assert.Empty(songs[2].NormalizedArtistCredits!);
            Assert.All(songs, s => Assert.Equal(LibraryBuildStatus.Done, s.LibraryBuildStatus));
        }
    }

    [Fact]
    public async Task Queue_MemberBatchedRefresh_SkipsConcurrentlyDeletedAndAlreadyPendingItems()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;
        var memberId = TestUsers.FriendId;

        int deletedId, pendingId, notFoundId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var now = DateTime.UtcNow.AddMinutes(-5);
            var item1 = new WishlistItem
            {
                OwnerUserId = memberId, Origin = WishlistItemOrigin.ArtistRequest,
                Artist = "Daft Punk", Album = "Discovery", Title = "One More Time",
                Status = WishlistItemStatus.NotFound, CreatedAtUtc = now, UpdatedAtUtc = now,
            };
            var item2 = new WishlistItem
            {
                OwnerUserId = memberId, Origin = WishlistItemOrigin.ArtistRequest,
                Artist = "Daft Punk", Album = "Discovery", Title = "Aerodynamic",
                Status = WishlistItemStatus.NotFound, CreatedAtUtc = now, UpdatedAtUtc = now,
            };
            var item3 = new WishlistItem
            {
                OwnerUserId = memberId, Origin = WishlistItemOrigin.ArtistRequest,
                Artist = "Daft Punk", Album = "Discovery", Title = "Digital Love",
                Status = WishlistItemStatus.NotFound, CreatedAtUtc = now, UpdatedAtUtc = now,
            };
            seed.WishlistItems.AddRange(item1, item2, item3);
            await seed.SaveChangesAsync();
            (deletedId, pendingId, notFoundId) = (item1.Id, item2.Id, item3.Id);
        }

        // Simulate concurrent deletion of item1 and concurrent requeue of item2 AFTER existing is loaded
        // and BEFORE AdmitRequestsAsync runs its batched refresh, by mutating in a second context during
        // ResolveSpotifyTrackIdsAsync (which runs between those two points).
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["d"] = Album("d", "Discovery", "Daft Punk", "One More Time", "Aerodynamic", "Digital Love", "Harder Better");
        var opts = EnricherOptions(o => o.MemberMaxOutstandingRequests = 50);

        await using var db = new MusicHoarderDbContext(options);
        var resolver = new CallbackIdentityResolver(async () =>
        {
            await using var other = new MusicHoarderDbContext(options);
            var toDelete = await other.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == deletedId);
            other.WishlistItems.Remove(toDelete);
            var toPending = await other.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == pendingId);
            toPending.Status = WishlistItemStatus.Pending;
            toPending.UpdatedAtUtc = DateTime.UtcNow;
            await other.SaveChangesAsync();
        });
        var queuer = new ArtistReleaseQueuer(
            db, deezer, resolver, Microsoft.Extensions.Options.Options.Create(opts),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ArtistReleaseQueuer>.Instance);

        var result = await queuer.QueueAsync(
            memberId, "Daft Punk", ["d"], ArtistReleaseKinds.Album,
            WishlistItemOrigin.ArtistRequest, 50, requeueFailed: true, default);

        // Only item3 ("Digital Love") was still NotFound and gets requeued; item1 was deleted concurrently
        // (detached & skipped), item2 was already Pending (skipped), and "Harder Better" was newly queued.
        Assert.Equal((1, 1), (result.Queued, result.Requeued));
        await using var verify = new MusicHoarderDbContext(options);
        var remaining = await verify.WishlistItems.IgnoreQueryFilters().OrderBy(w => w.Id).ToListAsync();
        Assert.DoesNotContain(remaining, w => w.Id == deletedId);
        Assert.Equal(WishlistItemStatus.Pending, remaining.Single(w => w.Id == pendingId).Status);
        Assert.Equal(WishlistItemStatus.Pending, remaining.Single(w => w.Id == notFoundId).Status);
        Assert.Equal(3, remaining.Count);
    }

    [Fact]
    public async Task Queue_MemberIncrementalClaimSync_DetectsConcurrentlyAddedWishlistItem()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;
        var memberId = TestUsers.FriendId;

        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["r1"] = Album("r1", "Album One", "Daft Punk", "Track A");
        deezer.Albums["r2"] = Album("r2", "Album Two", "Daft Punk", "Track B", "Track C");
        var opts = EnricherOptions(o => o.MemberMaxOutstandingRequests = 50);

        await using var db = new MusicHoarderDbContext(options);
        var queuer = Queuer(db, deezer, opts);

        var first = await queuer.QueueAsync(
            memberId, "Daft Punk", ["r1"], ArtistReleaseKinds.Album,
            WishlistItemOrigin.ArtistRequest, 50, requeueFailed: true, default);
        Assert.Equal(1, first.Queued);

        // Concurrent writer inserts "Track B" for the same member between release 1 and release 2.
        await using (var other = new MusicHoarderDbContext(options))
        {
            var now = DateTime.UtcNow;
            other.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = memberId,
                Origin = WishlistItemOrigin.UserRequested,
                Artist = "Daft Punk",
                Album = "Some Playlist",
                Title = "Track B",
                Status = WishlistItemStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            });
            await other.SaveChangesAsync();
        }

        var second = await queuer.QueueAsync(
            memberId, "Daft Punk", ["r2"], ArtistReleaseKinds.Album,
            WishlistItemOrigin.ArtistRequest, 50, requeueFailed: true, default);

        // Incremental claim sync detected Track B as already queued and only queued Track C.
        Assert.Equal((1, 1), (second.Queued, second.AlreadyQueued));
    }

    [PostgresFact]
    public async Task ArtistSongs_LoadAsync_UsesIndexesAndAvoidsSeqScanOnPostgres()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        await using (var seed = pg.NewContext())
        {
            var songs = new List<SongMetadata>(2_005)
            {
                Song("Halo", "I Am... Sasha Fierce", albumArtist: "Beyoncé", artists: "Beyoncé"),
                Song("Formation", "Lemonade", albumArtist: "Beyoncé", artists: "Beyoncé"),
                Song("Telephone", "The Fame Monster", albumArtist: "Lady Gaga", artists: "Lady Gaga; Beyoncé"),
            };
            for (var i = 0; i < 2_000; i++)
            {
                var song = Song(
                    title: $"Noise Track {i}",
                    album: $"Noise Album {i % 200}",
                    albumArtist: $"Noise Artist {i % 150}",
                    artists: $"Noise Artist {i % 150}");
                song.SourcePath = $"/src/noise/{i}.flac";
                songs.Add(song);
            }
            seed.Songs.AddRange(songs);
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
        }

        var interceptor = new SqlCaptureInterceptor();
        await using var db = pg.NewContext(null, interceptor);
        var loaded = await ArtistSongs.LoadAsync(
            db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == Owner), "Beyonce", default);

        Assert.Equal(["Formation", "Halo", "Telephone"], loaded.Select(s => s.Title!).Order(StringComparer.Ordinal).ToArray());

        var songsQuery = Assert.Single(interceptor.Captured, q => q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal));
        Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedArtistCredits\"", songsQuery.Sql, StringComparison.Ordinal);

        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        await using var cmd = explainDb.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + songsQuery.Sql;
        foreach (var (name, value) in songsQuery.Parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        var json = (string)(await cmd.ExecuteScalarAsync())!;
        var (nodeTypes, actualRows) = ParseExplainPlan(json);

        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Equal(3, actualRows);
    }

    [PostgresFact]
    public async Task Queue_MemberBulkAcquire_RunsConstantSongsQuery_BatchedReloads_AndIncrementalClaimSyncs()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        var memberId = TestUsers.FriendId;
        const int releaseCount = 5;
        const int tracksPerRelease = 10;

        await using (var seed = pg.NewContext())
        {
            var songs = new List<SongMetadata>(200);
            for (var i = 0; i < 200; i++)
            {
                var isTarget = i < 3;
                var song = Song(
                    title: $"Owned Track {i}",
                    album: isTarget ? "Owned Album" : $"Other Album {i % 50}",
                    albumArtist: isTarget ? "Beyoncé" : $"Other Artist {i % 50}",
                    artists: isTarget ? "Beyoncé" : $"Other Artist {i % 50}");
                song.OwnerUserId = memberId;
                song.SourcePath = $"/src/member/{i}.flac";
                songs.Add(song);
            }
            seed.Songs.AddRange(songs);

            var past = DateTime.UtcNow.AddMinutes(-10);
            var wishlist = new List<WishlistItem>(releaseCount * tracksPerRelease + 100);
            for (var r = 0; r < releaseCount; r++)
            {
                for (var t = 0; t < tracksPerRelease; t++)
                {
                    wishlist.Add(new WishlistItem
                    {
                        OwnerUserId = memberId,
                        Origin = WishlistItemOrigin.ArtistRequest,
                        CanonicalAlbumId = null,
                        Artist = "Beyoncé",
                        Album = $"Release {r}",
                        Title = $"Failed Track {r}-{t}",
                        Status = WishlistItemStatus.NotFound,
                        CreatedAtUtc = past,
                        UpdatedAtUtc = past,
                    });
                }
            }
            for (var i = 0; i < 100; i++)
            {
                wishlist.Add(new WishlistItem
                {
                    OwnerUserId = memberId,
                    Origin = WishlistItemOrigin.UserRequested,
                    Artist = $"Noise Artist {i}",
                    Album = $"Noise Album {i}",
                    Title = $"Noise Track {i}",
                    Status = WishlistItemStatus.Downloaded,
                    CreatedAtUtc = past,
                    UpdatedAtUtc = past,
                });
            }
            seed.WishlistItems.AddRange(wishlist);
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\"; ANALYZE \"WishlistItems\";");
        }

        var deezer = new FakeDeezerCatalogService();
        for (var r = 0; r < releaseCount; r++)
        {
            var tracks = Enumerable.Range(0, tracksPerRelease).Select(t => $"Failed Track {r}-{t}").ToArray();
            deezer.Albums[$"rel-{r}"] = Album($"rel-{r}", $"Release {r}", "Beyoncé", tracks);
        }

        var opts = EnricherOptions(o => o.MemberMaxOutstandingRequests = 200);
        var interceptor = new SqlCaptureInterceptor();
        await using var db = pg.NewContext(null, interceptor);
        var queuer = Queuer(db, deezer, opts);

        var totalRequeued = 0;
        for (var r = 0; r < releaseCount; r++)
        {
            var res = await queuer.QueueAsync(
                memberId, "Beyonce", [$"rel-{r}"], ArtistReleaseKinds.Album,
                WishlistItemOrigin.ArtistRequest, 200, requeueFailed: true, default);
            totalRequeued += res.Requeued;
        }

        Assert.Equal(releaseCount * tracksPerRelease, totalRequeued);

        // 1. Constant Songs query (1 per artist across all releases) with SQL normalized filters.
        var songsQueries = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal))
            .ToList();
        var songsQuery = Assert.Single(songsQueries);
        Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedArtistCredits\"", songsQuery.Sql, StringComparison.Ordinal);

        // 2. One batched refresh query per release (WHERE Id = ANY(...)) instead of T per-track ReloadAsync queries.
        var refreshQueries = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
                && q.Sql.Contains("\"Id\" = ANY", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(releaseCount, refreshQueries.Count);

        var singleRowReloads = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
                && q.Sql.Contains("\"Id\" =", StringComparison.Ordinal)
                && !q.Sql.Contains("\"Id\" = ANY", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(singleRowReloads);

        // 3. Initial full WishlistItems claim load happens at most once; subsequent syncs filter by UpdatedAtUtc >=.
        var claimQueries = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
                && q.Sql.Contains("\"SpotifyTrackId\"", StringComparison.Ordinal)
                && q.Sql.Contains("\"DeezerTrackId\"", StringComparison.Ordinal)
                && !q.Sql.Contains("\"CanonicalAlbumId\"", StringComparison.Ordinal))
            .ToList();
        var fullClaimLoads = claimQueries
            .Where(q => !q.Sql.Contains("\"UpdatedAtUtc\" >=", StringComparison.Ordinal))
            .ToList();
        var incrementalClaimSyncs = claimQueries
            .Where(q => q.Sql.Contains("\"UpdatedAtUtc\" >=", StringComparison.Ordinal))
            .ToList();
        Assert.Single(fullClaimLoads);
        Assert.Equal(releaseCount, incrementalClaimSyncs.Count);
    }

    private sealed class CallbackIdentityResolver(Func<Task> onResolve) : MusicHoarder.Api.Download.IAlbumCompletionIdentityResolver
    {
        public async Task<IReadOnlyDictionary<int, string>> ResolveSpotifyTrackIdsAsync(
            CanonicalAlbum album, IReadOnlyList<CanonicalAlbumTrack> tracks, CancellationToken ct)
        {
            await onResolve();
            return new Dictionary<int, string>();
        }
    }

    private sealed record CapturedCommand(string Sql, List<(string Name, object? Value)> Parameters);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<CapturedCommand> Captured { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Capture(DbCommand command)
        {
            var parameters = new List<(string, object?)>(command.Parameters.Count);
            foreach (DbParameter p in command.Parameters)
                parameters.Add((p.ParameterName, p.Value));
            Captured.Add(new CapturedCommand(command.CommandText, parameters));
        }
    }

    private static (List<string> NodeTypes, long ActualRows) ParseExplainPlan(string explainJson)
    {
        using var doc = JsonDocument.Parse(explainJson);
        var rootPlan = doc.RootElement[0].GetProperty("Plan");
        var nodes = new List<string>();
        CollectNodeTypes(rootPlan, nodes);
        var rows = rootPlan.GetProperty("Actual Rows").GetInt64();
        return (nodes, rows);
    }

    private static void CollectNodeTypes(JsonElement node, List<string> target)
    {
        if (node.TryGetProperty("Node Type", out var type))
            target.Add(type.GetString()!);
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
                CollectNodeTypes(child, target);
        }
    }

    [Fact]
    public async Task ReadBiggestEditionAsync_FetchesConcurrentlyBoundedTo4_AndBreaksTiesByInputOrder()
    {
        await using var db = NewContext();
        var deezer = new DelayedDeezerCatalogService(TimeSpan.FromMilliseconds(25));
        deezer.Albums["ed-0"] = Album("ed-0", "Discovery", "Daft Punk", "One", "Two", "Three");
        deezer.Albums["ed-1"] = Album("ed-1", "Discovery (Alt 1)", "Daft Punk", "One", "Two", "Three");
        deezer.Albums["ed-2"] = Album("ed-2", "Discovery (Alt 2)", "Daft Punk", "One", "Two", "Three");
        deezer.Albums["ed-3"] = Album("ed-3", "Discovery (Alt 3)", "Daft Punk", "One", "Two", "Three");
        deezer.Albums["ed-4"] = Album("ed-4", "Discovery (5th ignored)", "Daft Punk", "One", "Two", "Three", "Four", "Five");

        // Make the earliest edition finish last to prove tie-breaking uses input order, not completion order.
        deezer.PerAlbumDelay["ed-0"] = TimeSpan.FromMilliseconds(60);
        deezer.PerAlbumDelay["ed-1"] = TimeSpan.FromMilliseconds(15);
        deezer.PerAlbumDelay["ed-2"] = TimeSpan.FromMilliseconds(15);
        deezer.PerAlbumDelay["ed-3"] = TimeSpan.FromMilliseconds(15);

        var queuer = new ArtistReleaseQueuer(
            db, deezer, new NoIdentities(),
            Microsoft.Extensions.Options.Options.Create(EnricherOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ArtistReleaseQueuer>.Instance);

        var best = await queuer.ReadBiggestEditionAsync(["ed-0", "ed-1", "ed-2", "ed-3", "ed-4"], default);

        Assert.NotNull(best);
        Assert.Equal("ed-0", best.Id);
        Assert.Equal(4, deezer.AlbumCallCount);
        Assert.InRange(deezer.PeakConcurrency, 2, 4);
    }

    [Fact]
    public async Task ResolveIsrcsAsync_FetchesConcurrentlyBoundedTo4_StopsOnProviderError_AndPreservesResolvedIsrcs()
    {
        await using var db = NewContext();
        var deezer = new DelayedDeezerCatalogService(TimeSpan.FromMilliseconds(25));
        var ids = Enumerable.Range(0, 20).Select(i => $"t-{i}").ToList();
        foreach (var id in ids)
        {
            deezer.TracksById[id] = new MusicHoarder.Api.Deezer.DeezerCatalogTrack(
                id, $"Track {id}", "Daft Punk", "Discovery", 2020, 1, 200_000, $"ISRC-{id}");
        }

        // Let the first 4 concurrent lookups succeed, then fail t-4 with a provider outage error.
        var resolvedFirstWave = 0;
        var firstWaveDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deezer.PerTrackDelay["t-0"] = TimeSpan.FromMilliseconds(20);
        deezer.PerTrackDelay["t-1"] = TimeSpan.FromMilliseconds(20);
        deezer.PerTrackDelay["t-2"] = TimeSpan.FromMilliseconds(20);
        deezer.PerTrackDelay["t-3"] = TimeSpan.FromMilliseconds(20);
        deezer.OnTrackResolved = id =>
        {
            if (id is "t-0" or "t-1" or "t-2" or "t-3" && Interlocked.Increment(ref resolvedFirstWave) == 4)
                firstWaveDone.TrySetResult();
        };
        deezer.TrackFailureForId = id => id == "t-4" ? new HttpRequestException("Deezer 503") : null;
        deezer.BeforeTrackLookup = async (id, ct) =>
        {
            if (id == "t-4")
                await firstWaveDone.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        };

        var queuer = new ArtistReleaseQueuer(
            db, deezer, new NoIdentities(),
            Microsoft.Extensions.Options.Options.Create(EnricherOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ArtistReleaseQueuer>.Instance);

        var isrcs = await queuer.ResolveIsrcsAsync(ids, default);

        Assert.InRange(deezer.PeakConcurrency, 2, 4);
        Assert.True(deezer.TrackCallCount < ids.Count,
            $"Expected provider error to cancel remaining ISRC lookups, but ran {deezer.TrackCallCount}/{ids.Count}.");
        Assert.Equal("ISRC-t-0", isrcs["t-0"]);
        Assert.Equal("ISRC-t-1", isrcs["t-1"]);
        Assert.Equal("ISRC-t-2", isrcs["t-2"]);
        Assert.Equal("ISRC-t-3", isrcs["t-3"]);
        Assert.DoesNotContain("t-4", isrcs.Keys);
    }

    [Fact]
    public async Task QueueBatchAsync_ColdCache10Releases_UsesBoundedConcurrencyAndBatchedSaveChanges()
    {
        const int releaseCount = 10;
        const int editionsPerRelease = 4;
        const int tracksPerRelease = 10;
        const int delayMs = 25;

        var interceptor = new SaveChangesCountingInterceptor();
        await using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .AddInterceptors(interceptor)
                .Options);
        var deezer = BuildColdCacheFake(releaseCount, editionsPerRelease, tracksPerRelease, delayMs);
        var queuer = new ArtistReleaseQueuer(
            db, deezer, new NoIdentities(),
            Microsoft.Extensions.Options.Options.Create(EnricherOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ArtistReleaseQueuer>.Instance);

        var requests = Enumerable.Range(0, releaseCount)
            .Select(r => new ReleaseQueueRequest(
                Key: $"rel-{r}",
                EditionIds: Enumerable.Range(0, editionsPerRelease).Select(e => $"rel-{r}-ed-{e}").ToArray(),
                Kind: ArtistReleaseKinds.Album))
            .ToList();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var batch = await queuer.QueueBatchAsync(
            Owner, "Daft Punk", requests, WishlistItemOrigin.ArtistRequest,
            trackBudget: 500, requeueFailed: true, default);
        sw.Stop();

        Assert.Equal(0, batch.SkippedReleases);
        Assert.Equal(releaseCount, batch.Results.Count);
        Assert.Equal(releaseCount * tracksPerRelease, batch.Results.Sum(r => r.Result.Queued));

        var savedItems = await db.WishlistItems.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(releaseCount * tracksPerRelease, savedItems.Count);
        Assert.All(savedItems, item => Assert.False(string.IsNullOrWhiteSpace(item.Isrc)));

        // Bounded concurrency: >1 concurrent calls and never exceeding 4.
        Assert.InRange(deezer.PeakConcurrency, 2, 4);

        // Sequential minimum for 40 album + 100 ISRC lookups at 25ms is 3,500ms; bounded concurrency
        // should stay well below sequential execution.
        const long sequentialFloorMs = (releaseCount * editionsPerRelease + releaseCount * tracksPerRelease) * delayMs;
        Assert.True(sw.ElapsedMilliseconds < sequentialFloorMs,
            $"Expected concurrent batch ({sw.ElapsedMilliseconds}ms) to beat sequential floor ({sequentialFloorMs}ms).");

        // SaveChangesAsync scales with window count (3 windows x 2 saves = 6), not release count (10 x 2 = 20).
        Assert.InRange(interceptor.SaveChangesCount, 1, 6);
    }

    [Fact]
    public async Task QueueBatchAsync_PreservesErrorIsolationBudgetStoppingAndWindowDeduplication()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["a1"] = Album("a1", "Album One", "Daft Punk", "Track 1", "Track 2", "Track 3");
        deezer.Albums["a2"] = Album("a2", "Album Two", "Daft Punk", "Track 3", "Track 4", "Track 5");
        deezer.Albums["a3"] = Album("a3", "Album Three", "Daft Punk", "Track 6", "Track 7");
        var queuer = Queuer(db, deezer);

        var requests = new List<ReleaseQueueRequest>
        {
            new("empty", [], ArtistReleaseKinds.Album),
            new("missing", ["nope"], ArtistReleaseKinds.Album),
            new("r1", ["a1"], ArtistReleaseKinds.Album),
            new("r2", ["a2"], ArtistReleaseKinds.Album),
            new("r3", ["a3"], ArtistReleaseKinds.Album),
        };

        // Budget of 4: r1 queues 3 (remaining 1), r2 skips Track 3 (already queued in same window),
        // queues Track 4 (remaining 0) and caps Track 5, and r3 is skipped.
        var batch = await queuer.QueueBatchAsync(
            Owner, "Daft Punk", requests, WishlistItemOrigin.ArtistRequest,
            trackBudget: 4, requeueFailed: true, default);

        Assert.Equal(1, batch.SkippedReleases);
        Assert.Equal(4, batch.Results.Count);
        Assert.Equal("No edition ids.", batch.Results[0].Result.Error);
        Assert.NotNull(batch.Results[1].Result.Error);
        Assert.Equal((3, 0, 0), (batch.Results[2].Result.Queued, batch.Results[2].Result.AlreadyQueued, batch.Results[2].Result.Capped));
        Assert.Equal((1, 1, 1), (batch.Results[3].Result.Queued, batch.Results[3].Result.AlreadyQueued, batch.Results[3].Result.Capped));
        Assert.Equal(4, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    private static DelayedDeezerCatalogService BuildColdCacheFake(
        int releaseCount, int editionsPerRelease, int tracksPerRelease, int delayMs)
    {
        var deezer = new DelayedDeezerCatalogService(TimeSpan.FromMilliseconds(delayMs));
        for (var r = 0; r < releaseCount; r++)
        {
            for (var e = 0; e < editionsPerRelease; e++)
            {
                var id = $"rel-{r}-ed-{e}";
                var trackCount = e == editionsPerRelease - 1 ? tracksPerRelease : tracksPerRelease - 1;
                var tracks = Enumerable.Range(1, trackCount)
                    .Select(t => new MusicHoarder.Api.Deezer.DeezerAlbumTrackItem(1, t, $"Album {r} Track {t}", 200_000, $"{id}-t{t}"))
                    .ToList();
                deezer.Albums[id] = new MusicHoarder.Api.Deezer.DeezerAlbumDetail(
                    id, $"Album {r}", "Daft Punk", 2020, $"https://cdn/{id}.jpg", tracks);
                foreach (var t in tracks)
                {
                    deezer.TracksById[t.Id!] = new MusicHoarder.Api.Deezer.DeezerCatalogTrack(
                        t.Id!, t.Title!, "Daft Punk", $"Album {r}", 2020, t.TrackNumber, 200_000, $"ISRC{r:D2}{t.TrackNumber:D4}");
                }
            }
        }
        return deezer;
    }

    private sealed class SaveChangesCountingInterceptor : SaveChangesInterceptor
    {
        private int _count;
        public int SaveChangesCount => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class DelayedDeezerCatalogService(TimeSpan delay) : MusicHoarder.Api.Deezer.IDeezerCatalogService
    {
        private int _inFlight;
        private int _peakConcurrency;
        private int _albumCalls;
        private int _trackCalls;

        public Dictionary<string, MusicHoarder.Api.Deezer.DeezerAlbumDetail> Albums { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, MusicHoarder.Api.Deezer.DeezerCatalogTrack> TracksById { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, TimeSpan> PerAlbumDelay { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, TimeSpan> PerTrackDelay { get; } = new(StringComparer.Ordinal);
        public Func<string, CancellationToken, Task>? BeforeTrackLookup { get; set; }
        public Action<string>? OnTrackResolved { get; set; }
        public Func<string, Exception?>? TrackFailureForId { get; set; }

        public int PeakConcurrency => Volatile.Read(ref _peakConcurrency);
        public int AlbumCallCount => Volatile.Read(ref _albumCalls);
        public int TrackCallCount => Volatile.Read(ref _trackCalls);

        private void EnterCall()
        {
            var current = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var seen = Volatile.Read(ref _peakConcurrency);
                if (current <= seen) break;
                if (Interlocked.CompareExchange(ref _peakConcurrency, current, seen) == seen) break;
            }
        }

        private void ExitCall() => Interlocked.Decrement(ref _inFlight);

        public async Task<MusicHoarder.Api.Deezer.DeezerAlbumDetail?> GetAlbumAsync(string albumId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _albumCalls);
            EnterCall();
            try
            {
                var wait = PerAlbumDelay.TryGetValue(albumId, out var custom) ? custom : delay;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                return Albums.GetValueOrDefault(albumId);
            }
            finally
            {
                ExitCall();
            }
        }

        public async Task<MusicHoarder.Api.Deezer.DeezerCatalogTrack?> LookupByIdAsync(string id, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _trackCalls);
            EnterCall();
            try
            {
                if (BeforeTrackLookup is not null) await BeforeTrackLookup(id, ct);
                var wait = PerTrackDelay.TryGetValue(id, out var custom) ? custom : delay;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                if (TrackFailureForId?.Invoke(id) is { } failure) throw failure;
                var track = TracksById.GetValueOrDefault(id);
                OnTrackResolved?.Invoke(id);
                return track;
            }
            finally
            {
                ExitCall();
            }
        }

        public Task<MusicHoarder.Api.Deezer.DeezerCatalogTrack?> LookupByIsrcAsync(string isrc, CancellationToken ct = default) => Task.FromResult<MusicHoarder.Api.Deezer.DeezerCatalogTrack?>(null);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerCatalogTrack>>([]);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerCatalogTrack>> SearchTracksAsync(string query, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerCatalogTrack>>([]);
        public Task<string?> GetPreviewUrlAsync(string id, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerAlbumCandidate>>([]);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerArtistCandidate>> SearchArtistCandidatesAsync(string name, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerArtistCandidate>>([]);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerArtistCandidate>> SearchArtistsAsync(string query, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerArtistCandidate>>([]);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerAlbumCandidate>> SearchAlbumsAsync(string query, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerAlbumCandidate>>([]);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerCatalogTrack>?> GetArtistTopTracksAsync(string artistId, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerCatalogTrack>?>([]);
        public Task<MusicHoarder.Api.Deezer.DeezerArtistCandidate?> GetArtistAsync(string artistId, CancellationToken ct = default) => Task.FromResult<MusicHoarder.Api.Deezer.DeezerArtistCandidate?>(null);
        public Task<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerArtistRelease>?> GetArtistReleasesAsync(string artistId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MusicHoarder.Api.Deezer.DeezerArtistRelease>?>([]);
        public Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<MusicHoarder.Api.Deezer.DeezerPlaylistSummary?> GetPlaylistAsync(string id, CancellationToken ct = default) => Task.FromResult<MusicHoarder.Api.Deezer.DeezerPlaylistSummary?>(null);
        public Task<MusicHoarder.Api.Deezer.DeezerPlaylistTracksResult> GetPlaylistTracksAsync(string id, int? maxTracks = null, CancellationToken ct = default) => Task.FromResult(new MusicHoarder.Api.Deezer.DeezerPlaylistTracksResult([], true));
    }
}
