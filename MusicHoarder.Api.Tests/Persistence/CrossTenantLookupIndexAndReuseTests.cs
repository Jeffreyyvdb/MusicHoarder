using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Download;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// Verifies the cross-tenant hosted lookup indexes, sargable <c>NormalizedIsrc</c> columns and backfill,
/// single <c>AudioAssets</c> query across <see cref="StoredFileMatches.LockFileAsync"/> +
/// <see cref="StoredFileMatches.FindAsync"/>, and constant-query batched song-row loading inside
/// <see cref="AudioAssetRegistry.ClaimAsync"/> during <see cref="StoredTrackReuse.ReuseAsync"/>.
/// </summary>
public sealed class CrossTenantLookupIndexAndReuseTests : IDisposable
{
    private static readonly Guid Holder = WellKnownUsers.OwnerId;
    private static readonly Guid Member = TestUsers.FriendId;
    private static readonly Guid OtherTenant = TestUsers.SecondFriendId;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-xtenant-{Guid.NewGuid():N}");

    public CrossTenantLookupIndexAndReuseTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "source"));
        Directory.CreateDirectory(Path.Combine(_root, "downloads"));
        Directory.CreateDirectory(Path.Combine(_root, "dest"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Model_DefinesNormalizedIsrcColumnsAndCrossTenantPartialIndexes()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var songEntity = db.Model.FindEntityType(typeof(SongMetadata));
        Assert.NotNull(songEntity);
        Assert.NotNull(songEntity.FindProperty(nameof(SongMetadata.NormalizedIsrc)));

        var songSourcePathIdx = songEntity.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(SongMetadata.SourcePath)]));
        Assert.NotNull(songSourcePathIdx);
        Assert.Null(songSourcePathIdx.GetFilter());

        var songSpotifyIdx = songEntity.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(SongMetadata.SpotifyId)]));
        Assert.NotNull(songSpotifyIdx);
        Assert.Equal("\"SpotifyId\" IS NOT NULL AND \"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\"", songSpotifyIdx.GetFilter());

        var songIsrcIdx = songEntity.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(SongMetadata.NormalizedIsrc)]));
        Assert.NotNull(songIsrcIdx);
        Assert.Equal("\"NormalizedIsrc\" IS NOT NULL AND \"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\"", songIsrcIdx.GetFilter());

        var wishlistEntity = db.Model.FindEntityType(typeof(WishlistItem));
        Assert.NotNull(wishlistEntity);
        var wishlistNormalizedIsrc = wishlistEntity.FindProperty(nameof(WishlistItem.NormalizedIsrc));
        Assert.NotNull(wishlistNormalizedIsrc);
        Assert.Equal(32, wishlistNormalizedIsrc.GetMaxLength());

        var downloadedPrefix = $"\"Status\" = {(int)WishlistItemStatus.Downloaded} AND \"DownloadedFilePath\" IS NOT NULL AND ";
        foreach (var col in new[]
        {
            nameof(WishlistItem.SpotifyTrackId),
            nameof(WishlistItem.DeezerTrackId),
            nameof(WishlistItem.NormalizedIsrc),
            nameof(WishlistItem.DownloadedSourceId),
        })
        {
            var idx = wishlistEntity.GetIndexes()
                .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual([col]));
            Assert.NotNull(idx);
            Assert.Equal($"{downloadedPrefix}\"{col}\" IS NOT NULL", idx.GetFilter());
        }
    }

    [Fact]
    public async Task NormalizedIsrc_StaysSyncedAndBackfillsLegacyRows()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (var seed = new MusicHoarderDbContext(options))
        {
            var songs = new[]
            {
                MakeSong(Holder, "/a/1.flac", isrc: " us-abc-12-00001 "),
                MakeSong(Holder, "/a/2.flac", isrc: "gbxyz9900002"),
                MakeSong(Holder, "/a/3.flac", isrc: "   "),
                MakeSong(Holder, "/a/4.flac", isrc: null),
            };
            Assert.Equal("USABC1200001", songs[0].NormalizedIsrc);
            Assert.Equal("GBXYZ9900002", songs[1].NormalizedIsrc);
            Assert.Null(songs[2].NormalizedIsrc);
            Assert.Null(songs[3].NormalizedIsrc);

            var items = new[]
            {
                MakeWishlist(Holder, "t1", isrc: " fr-def-20-00001 "),
                MakeWishlist(Holder, "t2", isrc: "JP1234500002"),
                MakeWishlist(Holder, "t3", isrc: "   "),
            };
            Assert.Equal("FRDEF2000001", items[0].NormalizedIsrc);
            Assert.Equal("JP1234500002", items[1].NormalizedIsrc);
            Assert.Null(items[2].NormalizedIsrc);

            seed.Songs.AddRange(songs);
            seed.WishlistItems.AddRange(items);
            await seed.SaveChangesAsync();

            // Simulate pre-migration legacy rows where NormalizedIsrc is null.
            foreach (var s in songs)
                seed.Entry(s).Property(x => x.NormalizedIsrc).CurrentValue = null;
            foreach (var w in items)
                seed.Entry(w).Property(x => x.NormalizedIsrc).CurrentValue = null;
            await seed.SaveChangesAsync();
        }

        await using (var db = new MusicHoarderDbContext(options))
        {
            var firstPass = await NormalizedIsrcBackfill.BackfillAsync(db, batchSize: 1);
            Assert.Equal(4, firstPass); // 2 non-blank songs + 2 non-blank wishlist items

            var secondPass = await NormalizedIsrcBackfill.BackfillAsync(db, batchSize: 1);
            Assert.Equal(0, secondPass);

            var songs = await db.Songs.IgnoreQueryFilters().OrderBy(s => s.SourcePath).ToListAsync();
            Assert.Equal("USABC1200001", songs[0].NormalizedIsrc);
            Assert.Equal("GBXYZ9900002", songs[1].NormalizedIsrc);
            Assert.Null(songs[2].NormalizedIsrc);
            Assert.Null(songs[3].NormalizedIsrc);

            var items = await db.WishlistItems.IgnoreQueryFilters().OrderBy(w => w.Title).ToListAsync();
            Assert.Equal("FRDEF2000001", items[0].NormalizedIsrc);
            Assert.Equal("JP1234500002", items[1].NormalizedIsrc);
            Assert.Null(items[2].NormalizedIsrc);
        }
    }

    [PostgresFact]
    public async Task StoredTrackLookup_And_StoredFileMatches_UseIndexesWithoutSeqScan()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        var opts = HostedOptions();
        int targetEnrichSongId;
        int targetAssetId;
        string sharedPath = Path.Combine(_root, "dest", "shared-enrich.flac");

        await using (var seed = pg.NewContext())
        {
            // Seed 4 target stored tracks owned by Holder/OtherTenant across SpotifyId, DeezerId, ISRC, and YouTubeVideoId.
            var assetSp = MakeAsset("/store/sp.flac", "a".PadLeft(64, '0'), 200_000);
            var assetDz = MakeAsset("/store/dz.flac", "b".PadLeft(64, '0'), 210_000);
            var assetIsrc = MakeAsset("/store/isrc.flac", "c".PadLeft(64, '0'), 220_000);
            var assetYt = MakeAsset("/store/yt.flac", "d".PadLeft(64, '0'), 230_000);
            var assetEnrich = MakeAsset(sharedPath, "e".PadLeft(64, '0'), 240_000);
            seed.AudioAssets.AddRange(assetSp, assetDz, assetIsrc, assetYt, assetEnrich);
            await seed.SaveChangesAsync();
            targetAssetId = assetEnrich.Id;

            var songSp = MakeSong(Holder, assetSp.StoragePath, title: "Track SP", artist: "Artist SP", album: "Album SP",
                spotifyId: "sp-target-1", durationMs: 200_000, assetId: assetSp.Id);
            var songIsrc = MakeSong(OtherTenant, assetIsrc.StoragePath, title: "Track ISRC", artist: "Artist ISRC", album: "Album ISRC",
                isrc: " us-tgt-26-00001 ", durationMs: 220_000, assetId: assetIsrc.Id);
            var songDz = MakeSong(Holder, assetDz.StoragePath, title: "Track DZ", artist: "Artist DZ", album: "Album DZ",
                durationMs: 210_000, assetId: assetDz.Id);
            var songYt = MakeSong(Holder, assetYt.StoragePath, title: "Track YT", artist: "Artist YT", album: "Album YT",
                durationMs: 230_000, assetId: assetYt.Id);

            // Enrichment pair on the same hosted AudioAsset.
            var enrichedFirst = MakeSong(Holder, sharedPath, title: "Shared Title", artist: "Shared Artist", album: "Shared Album",
                durationMs: 240_000, assetId: assetEnrich.Id);
            var enrichedSecond = MakeSong(Member, Path.Combine(_root, "source", "member-copy.flac"),
                title: "Shared Title", artist: "Shared Artist", album: "Shared Album",
                durationMs: 240_000, assetId: assetEnrich.Id);

            seed.Songs.AddRange(songSp, songIsrc, songDz, songYt, enrichedFirst, enrichedSecond);
            await seed.SaveChangesAsync();
            targetEnrichSongId = enrichedSecond.Id;

            seed.SongProviderAttempts.Add(new SongProviderAttempt
            {
                SongId = enrichedFirst.Id,
                Provider = EnrichmentProvider.MusicBrainzWeb,
                Status = ProviderAttemptStatus.Matched,
                AttemptedAtUtc = DateTime.UtcNow,
                SearchQuery = ProviderSearchQuery.For(EnrichmentProvider.MusicBrainzWeb, enrichedFirst, opts.SourceDirectory),
                MatchedDataJson = JsonSerializer.Serialize(new EnrichmentProviderResult(
                    "Shared Artist", "Shared Artist", "Shared Title", 2024, 1,
                    "mb-shared", "mb-rel", "sp-shared", null, "USSHR2400001",
                    "MusicBrainzWeb", 0.95, [], EnrichmentStatus.Matched)),
            });

            var wlDz = MakeWishlist(Holder, "Track DZ", artist: "Artist DZ", album: "Album DZ",
                deezerId: "dz-target-1", durationMs: 210_000, status: WishlistItemStatus.Downloaded,
                downloadedPath: assetDz.StoragePath, downloadedSongId: songDz.Id);
            var wlYt = MakeWishlist(Holder, "Track YT", artist: "Artist YT", album: "Album YT",
                durationMs: 230_000, status: WishlistItemStatus.Downloaded,
                downloadedPath: assetYt.StoragePath, downloadedSongId: songYt.Id,
                downloadProvider: YtDlpDownloadProvider.ProviderName, downloadedSourceId: "yt-target-1");
            var wlIsrc = MakeWishlist(OtherTenant, "Track ISRC", artist: "Artist ISRC", album: "Album ISRC",
                isrc: "us-tgt-26-00001", durationMs: 220_000, status: WishlistItemStatus.Downloaded,
                downloadedPath: assetIsrc.StoragePath, downloadedSongId: songIsrc.Id);
            seed.WishlistItems.AddRange(wlDz, wlYt, wlIsrc);

            // Seed multi-tenant noise (2,000 songs + 2,000 wishlist items) so Postgres strongly prefers index scans.
            var noiseSongs = new List<SongMetadata>(2000);
            var noiseWishlist = new List<WishlistItem>(2000);
            for (var i = 0; i < 2000; i++)
            {
                var owner = i % 2 == 0 ? Holder : OtherTenant;
                var path = $"/noise/{owner:N}/{i}.flac";
                noiseSongs.Add(MakeSong(owner, path, title: $"Noise {i}", artist: $"Artist {i % 50}", album: $"Album {i % 100}",
                    spotifyId: $"sp-noise-{i}", isrc: $"USNOI{i:D7}", durationMs: 180_000));
                noiseWishlist.Add(MakeWishlist(owner, $"Noise {i}", artist: $"Artist {i % 50}", album: $"Album {i % 100}",
                    spotifyId: $"sp-noise-{i}", deezerId: $"dz-noise-{i}", isrc: $"USNOI{i:D7}",
                    status: i % 3 == 0 ? WishlistItemStatus.Downloaded : WishlistItemStatus.Pending,
                    downloadedPath: i % 3 == 0 ? path : null,
                    downloadedSourceId: i % 3 == 0 ? $"yt-noise-{i}" : null,
                    downloadProvider: i % 3 == 0 ? YtDlpDownloadProvider.ProviderName : null));
            }
            seed.Songs.AddRange(noiseSongs);
            seed.WishlistItems.AddRange(noiseWishlist);
            await seed.SaveChangesAsync();

            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"WishlistItems\";");
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"AudioAssets\";");
        }

        // 1. Verify StoredTrackLookup.FindAsync matches all 4 identifier types with zero Seq Scans on Songs / WishlistItems.
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContext(null, interceptor);

            var requests = new[]
            {
                MakeWishlist(Member, "Track SP", artist: "Artist SP", album: "Album SP", spotifyId: "sp-target-1", durationMs: 200_000, id: 1),
                MakeWishlist(Member, "Track DZ", artist: "Artist DZ", album: "Album DZ", deezerId: "dz-target-1", durationMs: 210_000, id: 2),
                MakeWishlist(Member, "Track ISRC", artist: "Artist ISRC", album: "Album ISRC", isrc: "US-TGT-26-00001", durationMs: 220_000, id: 3),
                MakeWishlist(Member, "Track YT", artist: "Artist YT", album: "Album YT", sourceUrl: "https://youtu.be/yt-target-1", youTubeVideoId: "yt-target-1", durationMs: 230_000, id: 4),
            };

            var found = await StoredTrackLookup.FindAsync(db, Member, requests, opts, CancellationToken.None);
            Assert.Equal(4, found.Count);
            Assert.Contains(1, found.Keys);
            Assert.Contains(2, found.Keys);
            Assert.Contains(3, found.Keys);
            Assert.Contains(4, found.Keys);

            var lookupQueries = interceptor.Captured
                .Where(q => IsTableSelect(q.Sql, "Songs") || IsTableSelect(q.Sql, "WishlistItems"))
                .ToList();
            Assert.NotEmpty(lookupQueries);

            foreach (var query in lookupQueries)
            {
                var seqScanTables = await FindSeqScanTablesAsync(pg, query);
                Assert.DoesNotContain("Songs", seqScanTables);
                Assert.DoesNotContain("WishlistItems", seqScanTables);
            }
        }

        // 2. Verify StoredFileMatches.LockFileAsync + FindAsync uses <= 1 AudioAssets query and zero Seq Scans on Songs.
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContext(null, interceptor);
            var song = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == targetEnrichSongId);
            interceptor.Captured.Clear();

            using var fileLock = await StoredFileMatches.LockFileAsync(db, song, CancellationToken.None);
            Assert.Equal(sharedPath, fileLock.StoragePath);

            var matches = await StoredFileMatches.FindAsync(
                db, song, [EnrichmentProvider.MusicBrainzWeb], fileLock.StoragePath,
                opts.SourceDirectory, DateTime.UtcNow, CancellationToken.None);

            var match = Assert.Single(matches);
            Assert.Equal(EnrichmentProvider.MusicBrainzWeb, match.Provider);
            Assert.Equal(ProviderAttemptStatus.Matched, match.Status);

            var audioAssetQueries = interceptor.Captured.Where(q => IsTableSelect(q.Sql, "AudioAssets")).ToList();
            Assert.Single(audioAssetQueries);

            var songsQueries = interceptor.Captured.Where(q => IsTableSelect(q.Sql, "Songs")).ToList();
            Assert.Single(songsQueries);
            var seqScanTables = await FindSeqScanTablesAsync(pg, songsQueries[0]);
            Assert.DoesNotContain("Songs", seqScanTables);
            Assert.Equal(targetAssetId, song.AudioAssetId);
        }
    }

    [PostgresFact]
    public async Task StoredTrackReuse_BatchesSongRowLookupInsideClaimAsync_WithConstantQueryCount()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        var opts = HostedOptions();
        var optionsWrapper = OptionsFactory.Create(opts);
        var registry = new AudioAssetRegistry(optionsWrapper, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance);
        var rows = TestDownloadedSongRows.Create();
        var enrichment = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var reuser = new StoredTrackReuse(registry, rows, enrichment, optionsWrapper, NullLogger<StoredTrackReuse>.Instance);

        var (smallSelectCount, smallReused) = await RunReuseBatchAsync(pg, reuser, registry, count: 5, batchPrefix: "b5");
        var (largeSelectCount, largeReused) = await RunReuseBatchAsync(pg, reuser, registry, count: 20, batchPrefix: "b20",
            softDeleteCount: 5, alreadyHeldCount: 1);

        Assert.Equal(5, smallReused);
        Assert.Equal(19, largeReused);
        // Inside AudioAssetRegistry.ClaimAsync, the query count (AudioAssets + Songs preload) must stay constant O(1)
        // regardless of whether 5 or 20 tracks are reused.
        Assert.Equal(smallSelectCount, largeSelectCount);
        Assert.True(largeSelectCount <= 2, $"Expected at most 2 SELECT queries under ClaimAsync, got {largeSelectCount}");
    }

    private async Task<(int ClaimSelectCount, int Reused)> RunReuseBatchAsync(
        PostgresTestDatabase pg, StoredTrackReuse reuser, AudioAssetRegistry registry,
        int count, string batchPrefix, int softDeleteCount = 0, int alreadyHeldCount = 0)
    {
        var items = new List<WishlistItem>(count);
        var revivedIds = new List<int>();
        var heldPath = string.Empty;

        await using (var seed = pg.NewContext())
        {
            for (var i = 0; i < count; i++)
            {
                var content = System.Text.Encoding.UTF8.GetBytes($"audio-bytes-{batchPrefix}-{i}");
                var sha = Convert.ToHexStringLower(SHA256.HashData(content));
                var contentPath = registry.ContentPath(sha, "flac");
                Directory.CreateDirectory(Path.GetDirectoryName(contentPath)!);
                await File.WriteAllBytesAsync(contentPath, content);

                var asset = MakeAsset(contentPath, sha, 200_000, content.Length);
                seed.AudioAssets.Add(asset);
                await seed.SaveChangesAsync();

                var holderSong = MakeSong(Holder, contentPath, title: $"Reuse {batchPrefix} {i}", artist: $"Artist {i}",
                    album: $"Album {i}", spotifyId: $"sp-{batchPrefix}-{i}", durationMs: 200_000, assetId: asset.Id);
                seed.Songs.Add(holderSong);

                if (i < softDeleteCount)
                {
                    var deleted = MakeSong(Member, contentPath, title: $"Old {i}", artist: $"Artist {i}",
                        album: $"Album {i}", durationMs: 200_000, assetId: asset.Id);
                    deleted.ReusedStoredFile = false;
                    deleted.IndexedAtUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                    deleted.FingerprintError = "stale error";
                    deleted.FingerprintFailedFileSizeBytes = 123;
                    deleted.FingerprintFailedLastModifiedUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                    deleted.LibraryBuildStatus = LibraryBuildStatus.Failed;
                    deleted.SoftDelete();
                    seed.Songs.Add(deleted);
                    await seed.SaveChangesAsync();
                    revivedIds.Add(deleted.Id);
                }
                else if (i >= softDeleteCount && i < softDeleteCount + alreadyHeldCount)
                {
                    var held = MakeSong(Member, contentPath, title: $"Held {i}", artist: $"Artist {i}",
                        album: $"Album {i}", durationMs: 200_000, assetId: asset.Id);
                    seed.Songs.Add(held);
                    heldPath = contentPath;
                }

                var wl = MakeWishlist(Member, $"Reuse {batchPrefix} {i}", artist: $"Artist {i}", album: $"Album {i}",
                    spotifyId: $"sp-{batchPrefix}-{i}", durationMs: 200_000, status: WishlistItemStatus.Downloading);
                seed.WishlistItems.Add(wl);
                items.Add(wl);
            }
            await seed.SaveChangesAsync();
        }

        var interceptor = new SqlCaptureInterceptor();
        int reused;
        await using (var db = pg.NewContext(null, interceptor))
        {
            var ids = items.Select(w => w.Id).ToList();
            var trackedItems = await db.WishlistItems.IgnoreQueryFilters().Where(w => ids.Contains(w.Id)).ToListAsync();
            interceptor.Captured.Clear();

            var (_, countReused) = await reuser.ReuseAsync(db, Member, trackedItems, CancellationToken.None);
            reused = countReused;
        }

        // Verify revival rules for soft-deleted rows.
        if (revivedIds.Count > 0)
        {
            await using var verify = pg.NewContext();
            var revived = await verify.Songs.IgnoreQueryFilters().Where(s => revivedIds.Contains(s.Id)).ToListAsync();
            Assert.Equal(revivedIds.Count, revived.Count);
            foreach (var song in revived)
            {
                Assert.Null(song.DeletedAtUtc);
                Assert.False(song.ReusedStoredFile);
                Assert.Equal(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), song.IndexedAtUtc);
                Assert.Null(song.FingerprintError);
                Assert.Null(song.FingerprintFailedFileSizeBytes);
                Assert.Null(song.FingerprintFailedLastModifiedUtc);
                Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
            }
        }

        if (heldPath.Length > 0)
        {
            await using var verify = pg.NewContext();
            var heldSongs = await verify.Songs.IgnoreQueryFilters()
                .Where(s => s.OwnerUserId == Member && s.SourcePath == heldPath)
                .ToListAsync();
            Assert.Single(heldSongs);
        }

        // The ClaimAsync phase begins right after StoredTrackLookup.FindAsync finishes.
        // StoredTrackLookup queries AudioAssets once, and then ClaimAsync queries AudioAssets once + Songs once.
        // Find the last AudioAssets SELECT (which is the ClaimAsync batch preload) and count all SELECTs from it onward.
        var lastAssetIdx = interceptor.Captured.FindLastIndex(q => IsTableSelect(q.Sql, "AudioAssets"));
        Assert.True(lastAssetIdx >= 0, "Expected AudioAssets SELECT inside ClaimAsync");
        var claimSelects = interceptor.Captured
            .Skip(lastAssetIdx)
            .Count(q => q.Sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));

        return (claimSelects, reused);
    }

    private MusicEnricherOptions HostedOptions() => new()
    {
        StorageMode = StorageMode.Hosted,
        SourceDirectory = Path.Combine(_root, "source"),
        DownloadDirectory = Path.Combine(_root, "downloads"),
        DestinationDirectory = Path.Combine(_root, "dest"),
        DownloadConcurrency = 4,
    };

    private static AudioAsset MakeAsset(string path, string sha256, int durationMs, long sizeBytes = 1024) => new()
    {
        StoragePath = path,
        Sha256 = sha256,
        Container = "flac",
        SizeBytes = sizeBytes,
        Bitrate = 900,
        DurationMs = durationMs,
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static SongMetadata MakeSong(
        Guid owner,
        string path,
        string? title = "Title",
        string? artist = "Artist",
        string? album = "Album",
        string? spotifyId = null,
        string? isrc = null,
        int? durationMs = 200_000,
        int? assetId = null) => new()
        {
            OwnerUserId = owner,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".flac",
            FileSizeBytes = 1024,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = title,
            Artist = artist,
            Album = album,
            SpotifyId = spotifyId,
            Isrc = isrc,
            DurationMs = durationMs,
            AudioAssetId = assetId,
            EnrichmentStatus = EnrichmentStatus.Matched,
        };

    private static WishlistItem MakeWishlist(
        Guid owner,
        string title,
        string artist = "Artist",
        string? album = "Album",
        string? spotifyId = null,
        string? deezerId = null,
        string? isrc = null,
        string? sourceUrl = null,
        string? youTubeVideoId = null,
        int durationMs = 200_000,
        WishlistItemStatus status = WishlistItemStatus.Pending,
        string? downloadedPath = null,
        int? downloadedSongId = null,
        string? downloadProvider = null,
        string? downloadedSourceId = null,
        int id = 0) => new()
        {
            Id = id,
            OwnerUserId = owner,
            Title = title,
            Artist = artist,
            Album = album,
            SpotifyTrackId = spotifyId,
            DeezerTrackId = deezerId,
            Isrc = isrc,
            SourceUrl = sourceUrl,
            YouTubeVideoId = youTubeVideoId,
            DurationMs = durationMs,
            Status = status,
            DownloadedFilePath = downloadedPath,
            DownloadedSongId = downloadedSongId,
            DownloadProvider = downloadProvider,
            DownloadedSourceId = downloadedSourceId,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };

    private static bool IsTableSelect(string sql, string tableName) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && sql.Contains($"FROM \"{tableName}\"", StringComparison.Ordinal);

    private static async Task<List<string>> FindSeqScanTablesAsync(PostgresTestDatabase pg, CapturedQuery query)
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
        var seqScanTables = new List<string>();
        using var doc = JsonDocument.Parse(json);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
                Walk(plan, seqScanTables);
        }
        return seqScanTables;

        static void Walk(JsonElement node, List<string> tables)
        {
            if (node.TryGetProperty("Node Type", out var typeProp)
                && string.Equals(typeProp.GetString(), "Seq Scan", StringComparison.Ordinal)
                && node.TryGetProperty("Relation Name", out var relProp)
                && relProp.GetString() is { } rel)
            {
                tables.Add(rel);
            }
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                    Walk(child, tables);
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
