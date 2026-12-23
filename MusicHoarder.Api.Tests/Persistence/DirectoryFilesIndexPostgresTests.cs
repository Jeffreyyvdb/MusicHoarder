using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// Verifies that <see cref="DashboardEndpoints.GetDirectoryFiles"/> filters nested subfolders in SQL
/// without materializing subtree rows, and that both <c>GetDirectoryFiles</c> and
/// <c>EnrichmentEndpoints</c> folder enrichment prefix queries use the owner-scoped active
/// <c>text_pattern_ops</c> index (<c>IX_Songs_OwnerUserId_SourcePath_Active_Prefix</c>) on PostgreSQL
/// while preserving the existing unique <c>(OwnerUserId, SourcePath)</c> constraint.
/// </summary>
public class DirectoryFilesIndexPostgresTests(ITestOutputHelper output)
{
    private const string UniqueSourcePathIndexName = "IX_Songs_OwnerUserId_SourcePath";
    private const string PrefixSourcePathIndexName = "IX_Songs_OwnerUserId_SourcePath_Active_Prefix";

    [Fact]
    public void Model_DefinesOwnerScopedActiveSourcePathPrefixIndex_AndPreservesUniqueConstraint()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var designTimeModel = db.GetService<IDesignTimeModel>().Model;
        var songEntity = designTimeModel.FindEntityType(typeof(SongMetadata));
        Assert.NotNull(songEntity);

        var sourcePathIndexes = songEntity.GetIndexes()
            .Where(i => i.Properties.Select(p => p.Name).SequenceEqual(
            [
                nameof(SongMetadata.OwnerUserId),
                nameof(SongMetadata.SourcePath),
            ]))
            .ToList();

        var uniqueIndex = sourcePathIndexes.SingleOrDefault(i => i.GetDatabaseName() == UniqueSourcePathIndexName);
        Assert.NotNull(uniqueIndex);
        Assert.True(uniqueIndex.IsUnique);
        Assert.Null(uniqueIndex.GetFilter());

        var prefixIndex = sourcePathIndexes.SingleOrDefault(i => i.GetDatabaseName() == PrefixSourcePathIndexName);
        Assert.NotNull(prefixIndex);
        Assert.False(prefixIndex.IsUnique);
        Assert.Equal("\"DeletedAtUtc\" IS NULL", prefixIndex.GetFilter());

        var operators = prefixIndex.GetOperators();
        Assert.NotNull(operators);
        Assert.Equal(2, operators.Count);
        Assert.Null(operators[0]);
        Assert.Equal("text_pattern_ops", operators[1]);
    }

    [PostgresFact]
    public async Task GetDirectoryFiles_And_EnrichFolder_UseTextPatternOpsIndex_AndMaterializeOnlyDirectChildren()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedNestedLibraryAsync(pg);

        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/music",
        });
        var ownerAccessor = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);

        // 1. Top-level folder with 5 direct files + 2,500 nested subfolder songs:
        //    SQL must use the text_pattern_ops index and return ONLY the 5 direct rows.
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var payload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("TopFolder", db, opts, ownerAccessor));
            Assert.Equal("TopFolder", payload["Path"]?.GetValue<string>());
            Assert.Equal(5, payload["Count"]?.GetValue<int>());

            var fileNames = payload["Files"]!.AsArray()
                .Select(f => f!["FileName"]!.GetValue<string>())
                .ToList();
            Assert.Equal(
                ["01_alpha.flac", "02_Beta.mp3", "03_gamma.flac", "04_delta.mp3", "05_epsilon.flac"],
                fileNames);

            var query = Assert.Single(interceptor.Captured, q => IsSelectFrom(q.Sql, "Songs"));
            var (nodeTypes, indexNames, actualRows, planJson) = await ExplainAsync(pg, query);
            Assert.True(!nodeTypes.Contains("Seq Scan"), $"Expected index scan, got [{string.Join(", ", nodeTypes)}] for SQL:\n{query.Sql}\nPlan:\n{planJson}");
            Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
            Assert.Contains(PrefixSourcePathIndexName, indexNames);
            Assert.Equal(5, actualRows);
        }

        // 2. Folder with SQL LIKE wildcard characters (% and _) must not match sibling folder "100X_hits"
        //    and must still exclude nested subfolders in SQL.
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var payload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("100%_hits", db, opts, ownerAccessor));
            Assert.Equal(2, payload["Count"]?.GetValue<int>());
            var fileNames = payload["Files"]!.AsArray()
                .Select(f => f!["FileName"]!.GetValue<string>())
                .ToList();
            Assert.Equal(["a_direct.flac", "b_direct.mp3"], fileNames);

            var query = Assert.Single(interceptor.Captured, q => IsSelectFrom(q.Sql, "Songs"));
            var (nodeTypes, indexNames, actualRows, planJson) = await ExplainAsync(pg, query);
            Assert.True(!nodeTypes.Contains("Seq Scan"), $"Expected index scan, got [{string.Join(", ", nodeTypes)}] for SQL:\n{query.Sql}\nPlan:\n{planJson}");
            Assert.Contains(PrefixSourcePathIndexName, indexNames);
            Assert.Equal(2, actualRows);
        }

        // 3. Root folder query (path = "") under SourceDirectory = "/music": returns only the 2 root files.
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var payload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("", db, opts, ownerAccessor));
            Assert.Equal(2, payload["Count"]?.GetValue<int>());
            var fileNames = payload["Files"]!.AsArray()
                .Select(f => f!["FileName"]!.GetValue<string>())
                .ToList();
            Assert.Equal(["root_a.mp3", "root_b.flac"], fileNames);

            var query = Assert.Single(interceptor.Captured, q => IsSelectFrom(q.Sql, "Songs"));
            var (_, _, actualRows, _) = await ExplainAsync(pg, query);
            Assert.Equal(2, actualRows);
        }

        // 4. Empty-prefix root query (SourceDirectory = "", path = ""): returns only bare filenames with no '/'.
        {
            var emptyOpts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "",
            });
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var payload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("", db, emptyOpts, ownerAccessor));
            Assert.Equal(1, payload["Count"]?.GetValue<int>());
            Assert.Equal("bare_root.mp3", payload["Files"]![0]!["FileName"]?.GetValue<string>());

            var query = Assert.Single(interceptor.Captured, q => IsSelectFrom(q.Sql, "Songs"));
            var (_, _, actualRows, _) = await ExplainAsync(pg, query);
            Assert.Equal(1, actualRows);
        }

        // 5. EnrichmentEndpoints folder prefix query (POST /api/enrichment/enrich/folder)
        //    must use the same owner-scoped text_pattern_ops index without a sequential scan.
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var prefix = EnrichmentEndpoints.ResolveFolderPrefix(opts.Value.SourceDirectory, "100%_hits");
            var ids = await db.Songs
                .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsManuallyApproved)
                .Where(s => s.SourcePath.StartsWith(prefix + "/"))
                .Select(s => s.Id)
                .ToListAsync();

            // 2 direct + 1 nested under /music/100%_hits/ (excludes /music/100X_hits/ and deleted rows)
            Assert.Equal(3, ids.Count);

            var query = Assert.Single(interceptor.Captured, q => IsSelectFrom(q.Sql, "Songs"));
            var (nodeTypes, indexNames, actualRows, planJson) = await ExplainAsync(pg, query);
            Assert.True(!nodeTypes.Contains("Seq Scan"), $"Expected index scan, got [{string.Join(", ", nodeTypes)}] for SQL:\n{query.Sql}\nPlan:\n{planJson}");
            Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
            Assert.Contains(PrefixSourcePathIndexName, indexNames);
            Assert.Equal(3, actualRows);
        }

        // 6. Before-and-after benchmark on the nested TopFolder (5 direct files + 250 nested songs):
        //    compare legacy subtree materialization (StartsWith -> ToListAsync -> IsDirectChild)
        //    against the new SQL direct-child query in GetDirectoryFiles.
        {
            const string prefix = "/music/TopFolder";
            const string prefixSlash = prefix + "/";

            async Task<(int SqlRows, int DirectCount, long AllocatedBytes, double ElapsedMs)> RunLegacySubtreeAsync()
            {
                await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser);
                var startBytes = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                var candidates = await db.Songs
                    .AsNoTracking()
                    .Where(s => s.DeletedAtUtc == null && s.SourcePath.StartsWith(prefixSlash))
                    .Select(s => new
                    {
                        s.Id,
                        s.SourcePath,
                        s.FileName,
                        s.Extension,
                        s.FileSizeBytes,
                        s.EnrichmentStatus,
                        s.LibraryBuildStatus,
                        s.MatchConfidence,
                        s.DestinationPath,
                    })
                    .ToListAsync();
                var files = candidates
                    .Where(s => DashboardEndpoints.IsDirectChild(s.SourcePath, prefix))
                    .OrderBy(s => s.FileName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                sw.Stop();
                var alloc = GC.GetAllocatedBytesForCurrentThread() - startBytes;
                return (candidates.Count, files.Count, alloc, sw.Elapsed.TotalMilliseconds);
            }

            async Task<(int SqlRows, int DirectCount, long AllocatedBytes, double ElapsedMs)> RunDirectChildSqlAsync()
            {
                var interceptor = new SqlCaptureInterceptor();
                await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);
                var startBytes = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                var payload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("TopFolder", db, opts, ownerAccessor));
                sw.Stop();
                var alloc = GC.GetAllocatedBytesForCurrentThread() - startBytes;
                var query = Assert.Single(interceptor.Captured, q => IsSelectFrom(q.Sql, "Songs"));
                var (_, _, actualRows, _) = await ExplainAsync(pg, query);
                return ((int)actualRows, payload["Count"]!.GetValue<int>(), alloc, sw.Elapsed.TotalMilliseconds);
            }

            // Warm up query plans / EF caches once before measuring.
            _ = await RunLegacySubtreeAsync();
            _ = await RunDirectChildSqlAsync();

            var before = await RunLegacySubtreeAsync();
            var after = await RunDirectChildSqlAsync();

            output.WriteLine(
                $"Benchmark (TopFolder: 5 direct, 250 nested) | " +
                $"BEFORE (subtree): sqlRows={before.SqlRows}, direct={before.DirectCount}, alloc={before.AllocatedBytes:N0} B, latency={before.ElapsedMs:F2} ms | " +
                $"AFTER (SQL direct-child): sqlRows={after.SqlRows}, direct={after.DirectCount}, alloc={after.AllocatedBytes:N0} B, latency={after.ElapsedMs:F2} ms");

            Assert.Equal(255, before.SqlRows);
            Assert.Equal(5, after.SqlRows);
            Assert.Equal(before.DirectCount, after.DirectCount);
        }
    }

    [PostgresFact]
    public async Task GetDirectoryFiles_ListsOnlyDirectChildren_WhenTheFolderNameHasEmoji()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using (var seed = pg.NewContext())
        {
            seed.Songs.AddRange(
                MakeSong(WellKnownUsers.OwnerId, "/music/🎵🎶/direct.flac"),
                MakeSong(WellKnownUsers.OwnerId, "/music/🎵🎶/a/deep.flac"));
            await seed.SaveChangesAsync();
        }

        await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser);
        var payload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles(
            "🎵🎶", db,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/music" }),
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser)));

        Assert.Equal(["direct.flac"], payload["Files"]!.AsArray().Select(f => f!["FileName"]!.GetValue<string>()));
    }

    private static async Task SeedNestedLibraryAsync(PostgresTestDatabase pg)
    {
        await using var db = pg.NewContext();
        var songs = new List<SongMetadata>(4000);

        // 5 direct files in /music/TopFolder (intentionally unsorted insertion order)
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/TopFolder/05_epsilon.flac", EnrichmentStatus.Pending, LibraryBuildStatus.Pending));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/TopFolder/02_Beta.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/TopFolder/01_alpha.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Pending));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/TopFolder/04_delta.mp3", EnrichmentStatus.Failed, LibraryBuildStatus.Pending));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/TopFolder/03_gamma.flac", EnrichmentStatus.NeedsReview, LibraryBuildStatus.Pending));

        // Soft-deleted direct file in /music/TopFolder (must be excluded)
        var deletedDirect = MakeSong(WellKnownUsers.OwnerId, "/music/TopFolder/99_deleted.flac");
        deletedDirect.DeletedAtUtc = DateTime.UtcNow;
        songs.Add(deletedDirect);

        // 250 nested subfolder songs under /music/TopFolder/Artist_NNN/Album_MM/track_K.flac
        for (var artist = 0; artist < 10; artist++)
        {
            for (var album = 0; album < 5; album++)
            {
                for (var track = 0; track < 5; track++)
                {
                    songs.Add(MakeSong(
                        WellKnownUsers.OwnerId,
                        $"/music/TopFolder/Artist_{artist:D3}/Album_{album:D2}/track_{track:D2}.flac"));
                }
            }
        }

        // 2,500 songs across other sibling folders so TopFolder is ~7% of the library (realistic selectivity)
        for (var folder = 0; folder < 10; folder++)
        {
            for (var i = 0; i < 250; i++)
            {
                songs.Add(MakeSong(
                    WellKnownUsers.OwnerId,
                    $"/music/OtherFolder_{folder:D2}/Album_{i / 10:D2}/track_{i:D4}.mp3"));
            }
        }

        // 200 songs in sibling folder /music/TopFolder-Extra/... (prefix collision guard)
        for (var i = 0; i < 200; i++)
        {
            songs.Add(MakeSong(
                WellKnownUsers.OwnerId,
                $"/music/TopFolder-Extra/track_{i:D4}.mp3"));
        }

        // 500 songs owned by another user in /music/TopFolder/... (tenant isolation guard)
        for (var i = 0; i < 500; i++)
        {
            songs.Add(MakeSong(
                TestCurrentUserAccessor.FriendUser.Id,
                $"/music/TopFolder/friend_track_{i:D4}.mp3"));
        }

        // Special-character folder /music/100%_hits/ vs /music/100X_hits/
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/100%_hits/b_direct.mp3"));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/100%_hits/a_direct.flac"));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/100%_hits/nested/deep.flac"));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/100X_hits/wrong_sibling.flac"));

        // Direct root files under /music/
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/root_b.flac"));
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "/music/root_a.mp3"));

        // Bare filename with no slash (for empty-prefix root query)
        songs.Add(MakeSong(WellKnownUsers.OwnerId, "bare_root.mp3"));

        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "Songs";""");
    }

    private static SongMetadata MakeSong(
        Guid ownerUserId,
        string sourcePath,
        EnrichmentStatus enrichment = EnrichmentStatus.Matched,
        LibraryBuildStatus build = LibraryBuildStatus.Pending) => new()
        {
            OwnerUserId = ownerUserId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = Path.GetExtension(sourcePath),
            FileSizeBytes = 1024,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = enrichment,
            LibraryBuildStatus = build,
        };

    private static JsonObject ToJsonObject(IResult result)
    {
        var value = Assert.IsAssignableFrom<IValueHttpResult>(result).Value;
        return JsonSerializer.SerializeToNode(value)!.AsObject();
    }

    private static bool IsSelectFrom(string sql, string tableName) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && sql.Contains($"\nFROM \"{tableName}\" AS", StringComparison.Ordinal);

    private static async Task<(List<string> NodeTypes, List<string> IndexNames, long ActualRows, string PlanJson)> ExplainAsync(
        PostgresTestDatabase pg, CapturedQuery query)
    {
        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        await using var cmd = explainDb.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + query.Sql;
        foreach (var (name, value) in query.Parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        var json = (string)(await cmd.ExecuteScalarAsync())!;
        var nodeTypes = new List<string>();
        var indexNames = new List<string>();
        long actualRows = 0;

        using var doc = JsonDocument.Parse(json);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
            {
                if (plan.TryGetProperty("Actual Rows", out var rows))
                    actualRows = rows.GetInt64();
                Walk(plan, nodeTypes, indexNames);
            }
        }

        return (nodeTypes, indexNames, actualRows, json);

        static void Walk(JsonElement node, List<string> types, List<string> indexes)
        {
            if (node.TryGetProperty("Node Type", out var typeProp) && typeProp.GetString() is { } t)
                types.Add(t);
            if (node.TryGetProperty("Index Name", out var idxProp) && idxProp.GetString() is { } idx)
                indexes.Add(idx);
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                    Walk(child, types, indexes);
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
