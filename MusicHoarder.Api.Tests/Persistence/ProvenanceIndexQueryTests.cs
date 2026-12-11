using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// Verifies that <see cref="SongProvenanceService.BuildAsync"/> and
/// <see cref="SpotifySaveDates.LoadForSongsAsync"/> use the dedicated provenance indexes
/// (<c>IX_Songs_OwnerUserId_AcquisitionIntent_NormalizedAlbumKey</c> and
/// <c>IX_SpotifyTrackLibraryMatches_OwnerUserId_MatchedSongId</c>) on PostgreSQL without
/// owner-wide sequential scans, while keeping soft-deleted seeds and mistaken-fill fallback intact.
/// </summary>
public class ProvenanceIndexQueryTests
{
    private const string DownloadDir = "/data/downloads";
    private const string SyncedDir = "/data/synced";
    private const double AlbumTitleThreshold = 85;
    private const string FillSeedIndexName = "IX_Songs_OwnerUserId_AcquisitionIntent_NormalizedAlbumKey";
    private const string LikedMatchIndexName = "IX_SpotifyTrackLibraryMatches_OwnerUserId_MatchedSongId";
    private const string LikedMatchPkName = "PK_SpotifyTrackLibraryMatches";
    private const string WishlistDownloadedIndexName = "IX_WishlistItems_OwnerUserId_DownloadedSongId";
    private const string WishlistDownloadedFkIndexName = "IX_WishlistItems_DownloadedSongId";
    private const string WishlistCanonicalAlbumIndexName = "IX_WishlistItems_CanonicalAlbumId";
    private const string WishlistSourceTrackItemIndexName = "IX_WishlistSourceTracks_WishlistItemId";

    [Fact]
    public void Model_DefinesProvenanceLookupIndexes()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var songEntity = db.Model.FindEntityType(typeof(SongMetadata));
        Assert.NotNull(songEntity);
        var songIndex = songEntity.GetIndexes().FirstOrDefault(i =>
            i.Properties.Select(p => p.Name).SequenceEqual(
            [
                nameof(SongMetadata.OwnerUserId),
                nameof(SongMetadata.AcquisitionIntent),
                nameof(SongMetadata.NormalizedAlbumKey),
            ]));
        Assert.NotNull(songIndex);
        Assert.Equal(FillSeedIndexName, songIndex.GetDatabaseName());

        var matchEntity = db.Model.FindEntityType(typeof(SpotifyTrackLibraryMatch));
        Assert.NotNull(matchEntity);
        var matchIndex = matchEntity.GetIndexes().FirstOrDefault(i =>
            i.Properties.Select(p => p.Name).SequenceEqual(
            [
                nameof(SpotifyTrackLibraryMatch.OwnerUserId),
                nameof(SpotifyTrackLibraryMatch.MatchedSongId),
            ]));
        Assert.NotNull(matchIndex);
        Assert.Equal(LikedMatchIndexName, matchIndex.GetDatabaseName());
        Assert.Equal(
            $"\"Source\" = '{SpotifyLibraryComparisonService.SourceLikedSync}' AND \"SpotifyAddedAtUtc\" IS NOT NULL AND \"MatchedSongId\" IS NOT NULL",
            matchIndex.GetFilter());
    }

    [PostgresFact]
    public async Task ProvenanceQueries_UseDedicatedIndexes_WithoutOwnerWideScans()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        var seeded = await SeedLargeLibraryAsync(pg);

        // 1. Mixed album page (explicit seed + album-fill tracks)
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var response = await SongProvenanceService.BuildAsync(
                db, seeded.AlbumSongIds, DownloadDir, SyncedDir, AlbumTitleThreshold, CancellationToken.None);

            Assert.Equal("Liked on Spotify · 3 filled in", response.Summary);
            var fill = response.Groups.Single(g => g.Reason == nameof(ProvenanceReason.AlbumFill));
            Assert.Equal(2, fill.Fill!.Seeds.Count);
            Assert.False(fill.Fill.Seeds[0].IsDeleted);
            Assert.True(fill.Fill.Seeds[1].IsDeleted);

            // Initial Songs lookup + DescribeFillsAsync seed lookup
            var songQueries = interceptor.Captured.Where(q => IsSelectFrom(q.Sql, "Songs")).ToList();
            Assert.Equal(2, songQueries.Count);
            var seedQuery = songQueries[1];
            Assert.Contains("\"NormalizedAlbumKey\"", seedQuery.Sql, StringComparison.Ordinal);
            var whereIdx = seedQuery.Sql.IndexOf("\nWHERE ", StringComparison.Ordinal);
            Assert.True(whereIdx >= 0);
            Assert.DoesNotContain("\"DeletedAtUtc\"", seedQuery.Sql[whereIdx..], StringComparison.Ordinal);
            await AssertUsesIndexAsync(pg, seedQuery, [FillSeedIndexName], maxRows: 5);

            // Scoped SpotifyTrackLibraryMatches queries (initial batch + out-of-batch deleted seed)
            var matchQueries = interceptor.Captured.Where(q => IsSelectFrom(q.Sql, "SpotifyTrackLibraryMatches")).ToList();
            Assert.Equal(2, matchQueries.Count);
            foreach (var mq in matchQueries)
            {
                await AssertUsesIndexAsync(pg, mq, [LikedMatchIndexName, LikedMatchPkName], maxRows: 5);
            }

            // Scoped WishlistItems queries (initial batch + DescribeFillsAsync + out-of-batch deleted seed)
            var wishlistQueries = interceptor.Captured.Where(q => IsSelectFrom(q.Sql, "WishlistItems")).ToList();
            Assert.NotEmpty(wishlistQueries);
            foreach (var wq in wishlistQueries)
            {
                await AssertUsesIndexAsync(
                    pg,
                    wq,
                    [WishlistDownloadedIndexName, WishlistDownloadedFkIndexName, WishlistCanonicalAlbumIndexName],
                    maxRows: 10);
            }

            // Scoped WishlistSourceTracks queries (movable candidates from requested songs + out-of-batch seed)
            var listingQueries = interceptor.Captured.Where(q => IsSelectFrom(q.Sql, "WishlistSourceTracks")).ToList();
            Assert.NotEmpty(listingQueries);
            foreach (var lq in listingQueries)
            {
                await AssertUsesIndexAsync(pg, lq, [WishlistSourceTrackItemIndexName], maxRows: 10);
            }
        }

        // 2. Single album-fill track with out-of-batch live + soft-deleted seeds
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var response = await SongProvenanceService.BuildAsync(
                db, [seeded.FillSongId], DownloadDir, SyncedDir, AlbumTitleThreshold, CancellationToken.None);

            var fill = Assert.Single(response.Groups);
            Assert.Equal(2, fill.Fill!.Seeds.Count);
            Assert.Equal("Liked on Spotify", fill.Fill.Seeds[0].Label);
            Assert.False(fill.Fill.Seeds[0].IsDeleted);
            Assert.Equal("From Spotify playlist “Late Night”", fill.Fill.Seeds[1].Label);
            Assert.True(fill.Fill.Seeds[1].IsDeleted);

            var seedQuery = interceptor.Captured.Where(q => IsSelectFrom(q.Sql, "Songs")).ElementAt(1);
            await AssertUsesIndexAsync(pg, seedQuery, [FillSeedIndexName], maxRows: 5);

            // Initial fill song has no SpotifyId, so its match query hits ONLY the partial MatchedSongId index!
            var matchQueries = interceptor.Captured.Where(q => IsSelectFrom(q.Sql, "SpotifyTrackLibraryMatches")).ToList();
            Assert.Equal(2, matchQueries.Count);
            await AssertUsesIndexAsync(pg, matchQueries[0], [LikedMatchIndexName], maxRows: 5);
            await AssertUsesIndexAsync(pg, matchQueries[1], [LikedMatchIndexName, LikedMatchPkName], maxRows: 5);
        }

        // 3. Mistaken canonical album fill: seed has a different artist key, matched via NormalizedAlbumKey
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var response = await SongProvenanceService.BuildAsync(
                db, [seeded.MistakenFillSongId], DownloadDir, SyncedDir, AlbumTitleThreshold, CancellationToken.None);

            var fill = Assert.Single(response.Groups);
            Assert.Equal(seeded.MistakenSeedSongId, Assert.Single(fill.Fill!.Seeds).SongId);
            Assert.Contains("mistook that album", fill.Explanation, StringComparison.Ordinal);

            var seedQuery = interceptor.Captured.Where(q => IsSelectFrom(q.Sql, "Songs")).ElementAt(1);
            await AssertUsesIndexAsync(pg, seedQuery, [FillSeedIndexName], maxRows: 5);
        }
    }

    private sealed record SeededIds(int[] AlbumSongIds, int FillSongId, int MistakenFillSongId, int MistakenSeedSongId);

    private static async Task<SeededIds> SeedLargeLibraryAsync(PostgresTestDatabase pg)
    {
        var likedAt = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
        var playlistAt = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        await using var seed = pg.NewContext();

        var playlist = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.Playlist,
            Name = "Late Night",
            SpotifyPlaylistId = "pl-late-night",
            TracksRecordedAtUtc = likedAt,
        };
        var liked = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
        };
        seed.WishlistSources.AddRange(playlist, liked);

        var discovery = new CanonicalAlbum
        {
            ArtistKey = "daft punk",
            AlbumKey = "discovery",
            DisplayArtist = "Daft Punk",
            DisplayTitle = "Discovery",
            Status = CanonicalAlbumStatus.Fetched,
        };
        var mistakenAlbum = new CanonicalAlbum
        {
            ArtistKey = "rigo dominguez y su grupo audaz",
            AlbumKey = "chiraq",
            DisplayArtist = "Rigo Dominguez y Su Grupo Audaz",
            DisplayTitle = "20 Éxitos Bailables",
            Status = CanonicalAlbumStatus.NotFound,
        };
        seed.CanonicalAlbums.AddRange(discovery, mistakenAlbum);

        var liveSeed = MakeSong($"{DownloadDir}/dp-1.opus", "Daft Punk", "Discovery", "One More Time");
        liveSeed.SpotifyId = "sp-dp-1-enriched";
        liveSeed.AcquiredAtUtc = playlistAt;

        var deletedSeed = MakeSong($"{DownloadDir}/dp-4.opus", "Daft Punk", "Discovery", "Harder Better");
        deletedSeed.AcquiredAtUtc = playlistAt.AddDays(-2);
        deletedSeed.SoftDelete();

        var fill1 = MakeSong($"{DownloadDir}/dp-2.opus", "Daft Punk", "Discovery", "Aerodynamic", SongAcquisitionIntent.AlbumFill);
        var fill2 = MakeSong($"{DownloadDir}/dp-3.opus", "Daft Punk", "Discovery", "Digital Love", SongAcquisitionIntent.AlbumFill);
        var fill3 = MakeSong($"{DownloadDir}/dp-5.opus", "Daft Punk", "Discovery", "Crescendolls", SongAcquisitionIntent.AlbumFill);

        var mistakenSeed = MakeSong($"{SyncedDir}/kanye-chiraq.mp3", "Kanye West", "CHIRAQ", "Awesome");
        var mistakenFill = MakeSong($"{DownloadDir}/rigo-1.opus", "Rigo Dominguez Y Su Grupo Audaz", "20 Éxitos Bailables", "Ni Juana la Cubana", SongAcquisitionIntent.AlbumFill);

        var noiseSongs = new List<SongMetadata>(2500);
        for (var i = 0; i < 2500; i++)
        {
            var s = MakeSong(
                $"{DownloadDir}/noise-{i}.opus",
                $"Noise Artist {i % 150}",
                $"Noise Album {i % 300}",
                $"Noise Track {i}");
            s.SpotifyId = $"sp-noise-{i}";
            noiseSongs.Add(s);
        }

        seed.Songs.AddRange(liveSeed, deletedSeed, fill1, fill2, fill3, mistakenSeed, mistakenFill);
        seed.Songs.AddRange(noiseSongs);
        await seed.SaveChangesAsync();

        var liveItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = playlist,
            Title = "One More Time",
            Artist = "Daft Punk",
            SpotifyTrackId = "sp-dp-1-item",
            SpotifyAddedAtUtc = playlistAt,
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = liveSeed.Id,
        };
        var deletedItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = playlist,
            Title = "Harder Better",
            Artist = "Daft Punk",
            SpotifyTrackId = "sp-dp-4-item",
            SpotifyAddedAtUtc = playlistAt.AddDays(-2),
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = deletedSeed.Id,
        };
        seed.WishlistItems.AddRange(liveItem, deletedItem);

        foreach (var fillSong in new[] { fill1, fill2, fill3 })
        {
            seed.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                Origin = WishlistItemOrigin.AlbumCompletion,
                CanonicalAlbumId = discovery.Id,
                Title = fillSong.Title!,
                Artist = "Daft Punk",
                Album = "Discovery",
                Status = WishlistItemStatus.Downloaded,
                DownloadedSongId = fillSong.Id,
                CreatedAtUtc = likedAt.AddHours(1),
                UpdatedAtUtc = likedAt.AddHours(1),
            });
        }

        seed.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Origin = WishlistItemOrigin.AlbumCompletion,
            CanonicalAlbumId = mistakenAlbum.Id,
            Title = mistakenFill.Title!,
            Artist = mistakenFill.Artist!,
            Album = mistakenFill.Album!,
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = mistakenFill.Id,
            CreatedAtUtc = likedAt.AddHours(2),
            UpdatedAtUtc = likedAt.AddHours(2),
        });

        var noiseItems = new List<WishlistItem>(2500);
        var noiseMatches = new List<SpotifyTrackLibraryMatch>(2500);
        for (var i = 0; i < noiseSongs.Count; i++)
        {
            var s = noiseSongs[i];
            noiseItems.Add(new WishlistItem
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                WishlistSource = playlist,
                Title = s.Title!,
                Artist = s.Artist!,
                SpotifyTrackId = $"sp-noise-{i}",
                SpotifyAddedAtUtc = playlistAt,
                Status = WishlistItemStatus.Downloaded,
                DownloadedSongId = s.Id,
            });
            noiseMatches.Add(new SpotifyTrackLibraryMatch
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = $"sp-noise-{i}",
                MatchedSongId = s.Id,
                Source = SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyAddedAtUtc = likedAt.AddMinutes(-i),
            });
        }
        seed.WishlistItems.AddRange(noiseItems);
        seed.SpotifyTrackLibraryMatches.AddRange(noiseMatches);
        seed.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SpotifyTrackId = "sp-dp-1-item",
            MatchedSongId = null,
            Source = SpotifyLibraryComparisonService.SourceLikedSync,
            SpotifyAddedAtUtc = likedAt,
        });
        await seed.SaveChangesAsync();

        seed.WishlistSourceTracks.AddRange(
            new WishlistSourceTrack { WishlistSourceId = liked.Id, Position = 0, WishlistItemId = liveItem.Id },
            new WishlistSourceTrack { WishlistSourceId = playlist.Id, Position = 0, WishlistItemId = deletedItem.Id });
        for (var i = 0; i < 500; i++)
        {
            seed.WishlistSourceTracks.Add(new WishlistSourceTrack
            {
                WishlistSourceId = playlist.Id,
                Position = i + 1,
                WishlistItemId = noiseItems[i].Id,
            });
        }
        await seed.SaveChangesAsync();

        await seed.Database.ExecuteSqlRawAsync(
            "ANALYZE \"Songs\"; ANALYZE \"WishlistItems\"; ANALYZE \"WishlistSourceTracks\"; ANALYZE \"SpotifyTrackLibraryMatches\";");

        return new SeededIds(
            [liveSeed.Id, fill1.Id, fill2.Id, fill3.Id],
            fill1.Id,
            mistakenFill.Id,
            mistakenSeed.Id);
    }

    private static SongMetadata MakeSong(
        string sourcePath,
        string artist,
        string album,
        string title,
        SongAcquisitionIntent intent = SongAcquisitionIntent.Explicit) => new()
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = Path.GetExtension(sourcePath),
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = title,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            AcquisitionIntent = intent,
        };

    private static bool IsSelectFrom(string sql, string tableName) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && sql.Contains($"\nFROM \"{tableName}\" AS", StringComparison.Ordinal);

    private static async Task AssertUsesIndexAsync(
        PostgresTestDatabase pg,
        CapturedQuery query,
        string[] allowedIndexes,
        long maxRows)
    {
        var (nodeTypes, indexNames, actualRows) = await ExplainAsync(pg, query);
        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Contains(indexNames, name => allowedIndexes.Contains(name, StringComparer.Ordinal));
        Assert.True(actualRows <= maxRows, $"Expected <= {maxRows} rows, got {actualRows} for SQL:\n{query.Sql}");
    }

    private static async Task<(List<string> NodeTypes, List<string> IndexNames, long ActualRows)> ExplainAsync(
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
        return ParseExplainPlan(json);
    }

    private static (List<string> NodeTypes, List<string> IndexNames, long ActualRows) ParseExplainPlan(string explainJson)
    {
        var nodeTypes = new List<string>();
        var indexNames = new List<string>();
        long actualRows = 0;

        using var doc = JsonDocument.Parse(explainJson);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
            {
                if (plan.TryGetProperty("Actual Rows", out var rows))
                    actualRows = rows.GetInt64();
                Walk(plan, nodeTypes, indexNames);
            }
        }

        return (nodeTypes, indexNames, actualRows);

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
