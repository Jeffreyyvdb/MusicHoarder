using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Persistence;

public class DashboardQueryConsolidationPostgresTests
{
    private static readonly CurrentUser Owner = new(WellKnownUsers.OwnerId, "owner@test", UserRole.Admin, "Owner");
    private static readonly CurrentUser OtherUser = new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "other@test", UserRole.Admin, "Other");
    private static readonly DateTime T0 = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task GetInsights_ReducesQueryCount_AndMatchesInMemoryPayload()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedParityLibraryAsync(pg);

        var interceptor = new SqlCaptureInterceptor();
        JsonObject pgPayload;
        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            pgPayload = ToJsonObject(await DashboardEndpoints.GetInsights(db));
        }

        // Consolidated from 9 queries down to 6:
        // 1) Songs scalar+built+extension, 2) LibraryWriteEvents, 3) WishlistItems,
        // 4) WishlistSources, 5) SongProviderAttempts, 6) Songs top-N + distinct CTE.
        Assert.Equal(6, interceptor.Captured.Count);
        var directSongQueries = interceptor.Captured.Count(q =>
            q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal)
            && !q.Sql.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
            && !q.Sql.Contains("FROM \"SongProviderAttempts\"", StringComparison.Ordinal));
        Assert.Equal(2, directSongQueries);

        // Compare against EF Core InMemory on the exact same dataset.
        var inMemOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seedMem = new MusicHoarderDbContext(inMemOptions))
            await SeedParityLibraryAsync(seedMem);

        JsonObject memPayload;
        await using (var memDb = new MusicHoarderDbContext(inMemOptions, new TestCurrentUserAccessor(Owner)))
            memPayload = ToJsonObject(await DashboardEndpoints.GetInsights(memDb));

        pgPayload.Remove("generatedAtUtc");
        memPayload.Remove("generatedAtUtc");
        Assert.Equal(
            memPayload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            pgPayload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Verify owner scoping on the raw SQL CTE too: OtherUser only sees their own artist/album.
        interceptor.Captured.Clear();
        JsonObject otherPayload;
        await using (var otherDb = pg.NewContextFor(OtherUser, interceptor))
            otherPayload = ToJsonObject(await DashboardEndpoints.GetInsights(otherDb));

        Assert.Equal(1, otherPayload["source"]!["indexed"]!.GetValue<int>());
        Assert.Equal(1, otherPayload["totals"]!["distinctArtists"]!.GetValue<int>());
        Assert.Equal("Foreign Artist", otherPayload["top"]!["artists"]![0]!["name"]!.GetValue<string>());
    }

    [PostgresFact]
    public async Task GetInsights_UnscopedContext_MatchesInMemoryPayload_AndOmitsOwnerPredicate()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedParityLibraryAsync(pg);

        var interceptor = new SqlCaptureInterceptor();
        JsonObject pgPayload;
        await using (var db = pg.NewContext(interceptors: interceptor))
        {
            Assert.Null(db.CurrentFilterUserId);
            pgPayload = ToJsonObject(await DashboardEndpoints.GetInsights(db));
        }

        Assert.Equal(6, interceptor.Captured.Count);
        var directSongQueries = interceptor.Captured.Count(q =>
            q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal)
            && !q.Sql.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
            && !q.Sql.Contains("FROM \"SongProviderAttempts\"", StringComparison.Ordinal));
        Assert.Equal(2, directSongQueries);

        var cteQuery = Assert.Single(interceptor.Captured, q => q.Sql.Contains("WITH built AS", StringComparison.Ordinal));
        Assert.DoesNotContain("\"OwnerUserId\"", cteQuery.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("IS NULL OR", cteQuery.Sql, StringComparison.OrdinalIgnoreCase);

        // Compare against an unscoped EF Core InMemory context on the exact same dataset.
        var inMemOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seedMem = new MusicHoarderDbContext(inMemOptions))
            await SeedParityLibraryAsync(seedMem);

        JsonObject memPayload;
        await using (var memDb = new MusicHoarderDbContext(inMemOptions))
            memPayload = ToJsonObject(await DashboardEndpoints.GetInsights(memDb));

        pgPayload.Remove("generatedAtUtc");
        memPayload.Remove("generatedAtUtc");
        NormalizeTiedProviders(pgPayload);
        NormalizeTiedProviders(memPayload);
        Assert.Equal(
            memPayload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            pgPayload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Aggregates across all owners (Owner + OtherUser) while excluding deleted songs.
        Assert.Equal(2, pgPayload["totals"]!["distinctArtists"]!.GetValue<int>());
        Assert.Equal(3, pgPayload["totals"]!["distinctAlbums"]!.GetValue<int>());
        var topArtists = pgPayload["top"]!["artists"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["Artist A", "Foreign Artist"], topArtists);

        static void NormalizeTiedProviders(JsonObject payload)
        {
            if (payload["quality"]?["byProvider"] is not JsonArray providers)
                return;
            var sorted = providers
                .Select(n => n!.DeepClone())
                .OrderByDescending(n => n["matched"]!.GetValue<int>())
                .ThenByDescending(n => n["total"]!.GetValue<int>())
                .ThenBy(n => n["provider"]!.GetValue<string>(), StringComparer.Ordinal)
                .ToArray();
            payload["quality"]!["byProvider"] = new JsonArray(sorted);
        }
    }

    [PostgresFact]
    public async Task GetStats_UsesSingleSongsQuery_AndPreservesExactPayload()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedParityLibraryAsync(pg);

        var interceptor = new SqlCaptureInterceptor();
        JsonObject pgPayload;
        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            pgPayload = ToJsonObject(await DashboardEndpoints.GetStats(db));
        }

        Assert.Single(interceptor.Captured);
        Assert.Contains("FROM \"Songs\"", interceptor.Captured[0].Sql, StringComparison.Ordinal);

        // Compare against EF Core InMemory on the exact same dataset.
        var inMemOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seedMem = new MusicHoarderDbContext(inMemOptions))
            await SeedParityLibraryAsync(seedMem);

        JsonObject memPayload;
        await using (var memDb = new MusicHoarderDbContext(inMemOptions, new TestCurrentUserAccessor(Owner)))
            memPayload = ToJsonObject(await DashboardEndpoints.GetStats(memDb));

        Assert.Equal(
            memPayload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            pgPayload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Deleted-only extension (.wav) must not appear in ByExtension.
        var exts = pgPayload["byExtension"]!.AsArray().Select(e => e!["extension"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain(".wav", exts);
    }

    [PostgresFact]
    public async Task ComputeRecentActivity_UsesIndexOrderedTopKScansWithoutSeqScanOrSort()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedLargeActivityCatalogAsync(pg, songCount: 6000);

        var interceptor = new SqlCaptureInterceptor();
        IReadOnlyList<RecentActivityEvent> pgEvents;
        await using (var db = pg.NewContextFor(Owner, interceptor))
        {
            var active = db.Songs.Where(s => s.DeletedAtUtc == null);
            pgEvents = await PipelineSnapshot.ComputeRecentActivityAsync(active, 50);
        }

        Assert.NotEmpty(pgEvents);
        Assert.Equal(6, interceptor.Captured.Count);

        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        var conn = explainDb.Database.GetDbConnection();

        foreach (var captured in interceptor.Captured)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + captured.Sql;
            foreach (var (name, value) in captured.Parameters)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }

            var json = (string)(await cmd.ExecuteScalarAsync())!;
            var nodeTypes = CollectPlanNodeTypes(json);

            Assert.True(!nodeTypes.Contains("Seq Scan"), $"Unexpected Seq Scan for SQL:\n{captured.Sql}\nPlan: {string.Join(", ", nodeTypes)}\n{json}");
            Assert.True(!nodeTypes.Contains("Sort"), $"Unexpected Sort for SQL:\n{captured.Sql}\nPlan: {string.Join(", ", nodeTypes)}\n{json}");
            Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan");
        }
    }

    [PostgresFact]
    public async Task GetOverview_MatchesInMemoryCountsAndRecentActivity()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedParityLibraryAsync(pg);

        var inMemOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seedMem = new MusicHoarderDbContext(inMemOptions))
            await SeedParityLibraryAsync(seedMem);

        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
        });

        JsonObject pgPayload;
        await using (var pgDb = pg.NewContextFor(Owner))
        {
            pgPayload = ToJsonObject(await DashboardEndpoints.GetOverview(
                pgDb, opts, new ScanProgressTracker(), new FingerprintProgressTracker(),
                new EnrichmentProgressTracker(), new JobManager(), new TestCurrentUserAccessor(Owner)));
        }

        JsonObject memPayload;
        await using (var memDb = new MusicHoarderDbContext(inMemOptions, new TestCurrentUserAccessor(Owner)))
        {
            memPayload = ToJsonObject(await DashboardEndpoints.GetOverview(
                memDb, opts, new ScanProgressTracker(), new FingerprintProgressTracker(),
                new EnrichmentProgressTracker(), new JobManager(), new TestCurrentUserAccessor(Owner)));
        }

        Assert.Equal(memPayload["job"]!.ToJsonString(), pgPayload["job"]!.ToJsonString());

        var pgActivityIds = pgPayload["recentActivity"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToList();
        var memActivityIds = memPayload["recentActivity"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(memActivityIds, pgActivityIds);
    }

    private static JsonObject ToJsonObject(IResult result)
    {
        var value = ((IValueHttpResult)result).Value!;
        return JsonSerializer.SerializeToNode(value, value.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
    }

    private static async Task SeedParityLibraryAsync(PostgresTestDatabase pg)
    {
        await using var db = pg.NewContext();
        await SeedParityLibraryAsync(db);
    }

    private static async Task SeedParityLibraryAsync(MusicHoarderDbContext db)
    {
        SongMetadata Song(Guid owner, int n, string ext = ".mp3") => new()
        {
            OwnerUserId = owner,
            SourcePath = $"/src/{owner:N}/{n}{ext}",
            FileName = $"{n}{ext}",
            Extension = ext,
            FileSizeBytes = 1_000_000L * n,
            LastModifiedUtc = T0.AddDays(n),
            IndexedAtUtc = T0.AddDays(n),
        };

        var s1 = Song(Owner.Id, 1, ".mp3");
        s1.LibraryBuildStatus = LibraryBuildStatus.Done;
        s1.DestinationPath = "/dest/1.mp3";
        s1.AcquiredAtUtc = T0.AddDays(10);
        s1.HasCoverArt = true;
        s1.LyricsStatus = LyricsStatus.Fetched;
        s1.EnrichmentStatus = EnrichmentStatus.Matched;
        s1.EnrichedAtUtc = T0.AddDays(10);
        s1.MatchConfidence = 0.95;
        s1.Fingerprint = "fp1";
        s1.MusicBrainzId = "mb1";
        s1.SpotifyId = "sp1";
        s1.Isrc = "isrc1";
        s1.Title = "Track 1";
        s1.Artist = "Artist A";
        s1.AlbumArtist = "Artist A";
        s1.Album = "Album 1";
        s1.DurationSeconds = 200;

        var s2 = Song(Owner.Id, 2, ".MP3");
        s2.LibraryBuildStatus = LibraryBuildStatus.Done;
        s2.DestinationPath = "/dest/2.mp3";
        s2.AcquiredAtUtc = null; // legacy in-library row
        s2.EnrichmentStatus = EnrichmentStatus.Matched;
        s2.EnrichedAtUtc = T0.AddDays(9);
        s2.MatchConfidence = 0.80;
        s2.Fingerprint = "fp2";
        s2.Artist = " artist a ";
        s2.AlbumArtist = null;
        s2.Album = "album 1 ";
        s2.DurationSeconds = 180;

        var s3 = Song(Owner.Id, 3, ".flac");
        s3.LibraryBuildStatus = LibraryBuildStatus.Done;
        s3.DestinationPath = "/dest/3.flac";
        s3.AcquiredAtUtc = T0.AddDays(8);
        s3.EnrichmentStatus = EnrichmentStatus.Matched;
        s3.EnrichedAtUtc = T0.AddDays(8);
        s3.MatchConfidence = 0.60;
        s3.AlbumArtist = "   "; // blank album artist wins over Artist and is skipped
        s3.Artist = "Ignored";
        s3.Album = "Untitled Artist Album";
        s3.DurationSeconds = 240;

        var s4 = Song(Owner.Id, 4, ".flac");
        s4.EnrichmentStatus = EnrichmentStatus.NeedsReview;
        s4.EnrichedAtUtc = T0.AddDays(7);
        s4.Fingerprint = "fp4";

        var s5 = Song(Owner.Id, 5, ".ogg");
        s5.EnrichmentStatus = EnrichmentStatus.Failed;
        s5.EnrichedAtUtc = T0.AddDays(6);
        s5.EnrichmentLastAttemptedAtUtc = T0.AddDays(6);

        var s6 = Song(Owner.Id, 6, ".ogg");
        s6.EnrichmentStatus = EnrichmentStatus.Matched;
        s6.EnrichedAtUtc = T0.AddDays(5);
        s6.LibraryBuildStatus = LibraryBuildStatus.Failed;
        s6.LibraryBuildLastAttemptedAtUtc = T0.AddDays(5);

        var s7 = Song(Owner.Id, 7, ".mp3");
        s7.EnrichmentStatus = EnrichmentStatus.Matched;
        s7.EnrichedAtUtc = T0.AddDays(4);

        // Deleted-only extension (.wav): must be excluded from ByExtension in GetStats.
        var deletedWav = Song(Owner.Id, 8, ".wav");
        deletedWav.DeletedAtUtc = T0.AddDays(8);
        deletedWav.LibraryBuildStatus = LibraryBuildStatus.Done;
        deletedWav.DestinationPath = "/dest/deleted.wav";
        deletedWav.AlbumArtist = "Deleted Artist";
        deletedWav.Album = "Deleted Album";

        // Foreign owner row: must never leak into Owner's results.
        var foreign = Song(OtherUser.Id, 9, ".flac");
        foreign.LibraryBuildStatus = LibraryBuildStatus.Done;
        foreign.DestinationPath = "/dest/foreign.flac";
        foreign.AlbumArtist = "Foreign Artist";
        foreign.Album = "Foreign Album";

        db.Songs.AddRange(s1, s2, s3, s4, s5, s6, s7, deletedWav, foreign);

        db.SongProviderAttempts.AddRange(
            new SongProviderAttempt { Song = s1, Provider = EnrichmentProvider.SpotifyAPI, Status = ProviderAttemptStatus.Matched, AttemptedAtUtc = T0 },
            new SongProviderAttempt { Song = s2, Provider = EnrichmentProvider.AcoustID, Status = ProviderAttemptStatus.NoMatch, AttemptedAtUtc = T0 },
            new SongProviderAttempt { Song = foreign, Provider = EnrichmentProvider.AppleMusic, Status = ProviderAttemptStatus.Matched, AttemptedAtUtc = T0 });

        db.LibraryWriteEvents.AddRange(
            new LibraryWriteEvent { OwnerUserId = Owner.Id, Kind = LibraryWriteEventKind.AlbumCoverWritten, WrittenAtUtc = T0, AlbumFolder = "/dest/Artist A/Album 1", FieldName = "Cover", NewValue = "written" },
            new LibraryWriteEvent { OwnerUserId = OtherUser.Id, Kind = LibraryWriteEventKind.AlbumCoverWritten, WrittenAtUtc = T0, AlbumFolder = "/dest/Foreign", FieldName = "Cover", NewValue = "written" });

        var liked = new WishlistSource { OwnerUserId = Owner.Id, SourceType = WishlistSourceType.LikedSongs, Name = "Liked" };
        var playlist = new WishlistSource { OwnerUserId = Owner.Id, SourceType = WishlistSourceType.Playlist, Name = "Mix", SpotifyPlaylistId = "pl1" };
        db.WishlistSources.AddRange(liked, playlist);
        db.WishlistItems.AddRange(
            new WishlistItem { OwnerUserId = Owner.Id, WishlistSource = liked, SpotifyTrackId = "l1", Title = "L1", Artist = "A", Status = WishlistItemStatus.Downloaded, DownloadedSong = s1 },
            new WishlistItem { OwnerUserId = Owner.Id, WishlistSource = liked, SpotifyTrackId = "l2", Title = "L2", Artist = "A", Status = WishlistItemStatus.Pending },
            new WishlistItem { OwnerUserId = Owner.Id, WishlistSource = playlist, SpotifyTrackId = "p1", Title = "P1", Artist = "A", Status = WishlistItemStatus.Downloaded, DownloadedSong = s2 });

        await db.SaveChangesAsync();
    }

    private static async Task SeedLargeActivityCatalogAsync(PostgresTestDatabase pg, int songCount)
    {
        await using var db = pg.NewContext();
        var songs = new List<SongMetadata>(songCount);
        for (var i = 0; i < songCount; i++)
        {
            // Use a modulus coprime to the branch switch (8) so Owner has > CandidateCap rows in every branch.
            var ownerId = i % 7 == 0 ? OtherUser.Id : Owner.Id;
            var stamp = T0.AddMinutes(-i);
            var song = new SongMetadata
            {
                OwnerUserId = ownerId,
                SourcePath = $"/src/{ownerId:N}/{i}.flac",
                FileName = $"{i}.flac",
                Extension = i % 2 == 0 ? ".flac" : ".mp3",
                FileSizeBytes = 10_000_000,
                LastModifiedUtc = stamp,
                IndexedAtUtc = stamp,
                Title = $"Track {i}",
                Artist = $"Artist {i % 100}",
                AlbumArtist = $"Artist {i % 100}",
                Album = $"Album {i % 200}",
                DurationSeconds = 210,
            };

            switch (i % 8)
            {
                case 0:
                    song.EnrichmentStatus = EnrichmentStatus.Failed;
                    song.EnrichedAtUtc = stamp;
                    song.EnrichmentLastAttemptedAtUtc = stamp;
                    break;
                case 1:
                    song.EnrichmentStatus = EnrichmentStatus.Matched;
                    song.EnrichedAtUtc = stamp;
                    song.LibraryBuildStatus = LibraryBuildStatus.Failed;
                    song.LibraryBuildLastAttemptedAtUtc = stamp;
                    break;
                case 2:
                    song.EnrichmentStatus = EnrichmentStatus.NeedsReview;
                    song.EnrichedAtUtc = stamp;
                    break;
                case 3:
                    song.EnrichmentStatus = EnrichmentStatus.Matched;
                    song.EnrichedAtUtc = stamp;
                    song.LibraryBuildStatus = LibraryBuildStatus.Done;
                    song.DestinationPath = $"/dest/legacy/{i}.flac";
                    song.AcquiredAtUtc = null;
                    break;
                case 4:
                    song.EnrichmentStatus = EnrichmentStatus.Matched;
                    song.EnrichedAtUtc = stamp;
                    song.DestinationPath = null;
                    song.PreviousDestinationPath = null;
                    break;
                default:
                    song.EnrichmentStatus = EnrichmentStatus.Matched;
                    song.EnrichedAtUtc = stamp;
                    song.LibraryBuildStatus = LibraryBuildStatus.Done;
                    song.DestinationPath = $"/dest/lib/{i}.flac";
                    song.AcquiredAtUtc = stamp;
                    break;
            }

            songs.Add(song);
        }

        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
    }

    private static List<string> CollectPlanNodeTypes(string explainJson)
    {
        var result = new List<string>();
        using var doc = JsonDocument.Parse(explainJson);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
                Walk(plan, result);
        }
        return result;

        static void Walk(JsonElement node, List<string> acc)
        {
            if (node.TryGetProperty("Node Type", out var typeProp) && typeProp.GetString() is { } t)
                acc.Add(t);
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                    Walk(child, acc);
            }
        }
    }

    private sealed record CapturedQuery(string Sql, List<(string Name, object? Value)> Parameters);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<CapturedQuery> Captured { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var parameters = new List<(string, object?)>();
            foreach (DbParameter p in command.Parameters)
                parameters.Add((p.ParameterName, p.Value));
            Captured.Add(new CapturedQuery(command.CommandText, parameters));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
