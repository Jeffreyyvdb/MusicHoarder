using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Tests.Auth;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// Verifies that the reordered composite index
/// <c>(OwnerUserId, DeletedAtUtc, NormalizedAlbumKey, NormalizedArtistKey, EnrichmentStatus)</c>
/// serves all single-album lookup endpoints via PostgreSQL index scans without sequential scans
/// or full-library tracked entity loads, while preserving exact match semantics across edition
/// qualifiers, collaborator credits, compilations, and punctuation-only titles.
/// </summary>
public class SingleAlbumIndexQueryTests
{
    private const string ReorderedIndexName = "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedAlbumKey_Normalize~";
    private const string NormalizedArtistIndexName = "IX_Songs_OwnerUserId_DeletedAtUtc_NormalizedArtistKey";

    private static readonly string[] HeavyTextColumns =
    [
        "PlainLyrics",
        "SyncedLyrics",
        "TranscribedPlainLyrics",
        "TranscribedSyncedLyrics",
        "RomanizedPlainLyrics",
        "RomanizedSyncedLyrics",
        "TranslatedPlainLyrics",
        "TranslatedSyncedLyrics",
        "Fingerprint",
        "LastWrittenTagsJson",
    ];

    [Fact]
    public void Model_DefinesReorderedNormalizedAlbumKeyCompositeIndex()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var songEntity = db.Model.FindEntityType(typeof(SongMetadata));
        Assert.NotNull(songEntity);

        var expectedColumns = new[]
        {
            nameof(SongMetadata.OwnerUserId),
            nameof(SongMetadata.DeletedAtUtc),
            nameof(SongMetadata.NormalizedAlbumKey),
            nameof(SongMetadata.NormalizedArtistKey),
            nameof(SongMetadata.EnrichmentStatus),
        };

        var index = songEntity.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(expectedColumns));
        Assert.NotNull(index);
        Assert.Equal(ReorderedIndexName, index.GetDatabaseName());
    }

    [PostgresFact]
    public async Task AllSingleAlbumQueries_UseReorderedCompositeIndex_WithoutSeqScan()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        var canonicalAlbum = await SeedLibraryAsync(pg);

        // 1. GetAlbumDetail (folder == null -> normalized-key + .ToLower() path)
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var result = await AlbumsEndpoints.GetAlbumDetail(
                "Daft Punk", "Discovery", null, null, db,
                EnrichOpts(), GradeOpts(), CancellationToken.None,
                new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser));

            Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);

            var songsQuery = Assert.Single(interceptor.Captured, q => IsSongsSelect(q.Sql));
            Assert.Contains("\"NormalizedAlbumKey\"", songsQuery.Sql, StringComparison.Ordinal);
            Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
            await AssertUsesNormalizedKeyIndexAsync(pg, songsQuery, expectedRows: 3);
        }

        // 2. GetAlbumDetail (demo ownership check + tracklist query)
        {
            var interceptor = new SqlCaptureInterceptor();
            var demoCaller = new TestCurrentUserAccessor(TestCurrentUserAccessor.DemoUser);
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.DemoUser, interceptor);

            var result = await AlbumsEndpoints.GetAlbumDetail(
                "Daft Punk", "Discovery", null, null, db,
                EnrichOpts(), GradeOpts(), CancellationToken.None, demoCaller);

            Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);

            var songQueries = interceptor.Captured.Where(q => IsSongsSelect(q.Sql)).ToList();
            Assert.Equal(2, songQueries.Count);
            foreach (var q in songQueries)
            {
                Assert.Contains("\"NormalizedAlbumKey\"", q.Sql, StringComparison.Ordinal);
                Assert.Contains("\"NormalizedArtistKey\"", q.Sql, StringComparison.Ordinal);
            }
            await AssertUsesNormalizedKeyIndexAsync(pg, songQueries[0], expectedRows: 1);
            await AssertUsesNormalizedKeyIndexAsync(pg, songQueries[1], expectedRows: 3);
        }

        // 3. GetAlbumTimeline
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var result = await AlbumsEndpoints.GetAlbumTimeline("Daft Punk", "Discovery", db, CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);

            var songsQuery = Assert.Single(interceptor.Captured, q => IsSongsSelect(q.Sql));
            Assert.Contains("\"NormalizedAlbumKey\"", songsQuery.Sql, StringComparison.Ordinal);
            Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
            await AssertUsesNormalizedKeyIndexAsync(pg, songsQuery, expectedRows: 3);
        }

        // 4. SharesEndpoints.WhereInAlbumShare
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContext(null, interceptor);

            var tracks = await SharesEndpoints
                .ProjectTracklist(SharesEndpoints.WhereInAlbumShare(db, WellKnownUsers.OwnerId, "discovery", "daft punk"))
                .ToListAsync();

            Assert.Equal(3, tracks.Count);

            var songsQuery = Assert.Single(interceptor.Captured, q => IsSongsSelect(q.Sql));
            Assert.Contains("\"NormalizedAlbumKey\"", songsQuery.Sql, StringComparison.Ordinal);
            Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
            await AssertUsesNormalizedKeyIndexAsync(pg, songsQuery, expectedRows: 3);
        }

        // 5. CanonicalAlbumConsolidator.ConsolidateAsync
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);
            var consolidator = new CanonicalAlbumConsolidator(
                EnrichOpts(), NullLogger<CanonicalAlbumConsolidator>.Instance);

            var result = await consolidator.ConsolidateAsync(db, "Daft Punk", "Discovery", CancellationToken.None);

            Assert.True(result.CanonicalFound);
            Assert.Equal(3, result.Matched);

            var songsQuery = Assert.Single(interceptor.Captured, q => IsSongsSelect(q.Sql));
            Assert.Contains("\"NormalizedAlbumKey\"", songsQuery.Sql, StringComparison.Ordinal);
            Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
            await AssertUsesNormalizedKeyIndexAsync(pg, songsQuery, expectedRows: 3);
        }

        // 6. AlbumGradingService.QueryOwnedSongs
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContext(null, interceptor);

            var owned = await AlbumGradingService.QueryOwnedSongs(db, WellKnownUsers.OwnerId, canonicalAlbum).ToListAsync();

            Assert.Equal(3, owned.Count);

            var songsQuery = Assert.Single(interceptor.Captured, q => IsSongsSelect(q.Sql));
            Assert.Contains("\"NormalizedAlbumKey\"", songsQuery.Sql, StringComparison.Ordinal);
            Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
            await AssertUsesNormalizedKeyIndexAsync(pg, songsQuery, expectedRows: 3);
        }

        // 7. EnrichmentEndpoints.RebuildAlbum (plain re-tag fallback: canonical disabled)
        {
            var interceptor = new SqlCaptureInterceptor();
            var ownerCaller = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
            List<CapturedQuery> songQueries;
            await using (var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor))
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                var consolidator = new CanonicalAlbumConsolidator(
                    EnrichOpts(enableCanonical: false), NullLogger<CanonicalAlbumConsolidator>.Instance);

                var result = await EnrichmentEndpoints.RebuildAlbum(
                    "Daft Punk", "Discovery", db, ownerCaller, new JobManager(),
                    new OnlineAvailability(), consolidator, EnrichOpts(enableCanonical: false),
                    CancellationToken.None);

                Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
                songQueries = interceptor.Captured.Where(q => IsSongsSelect(q.Sql)).ToList();
                await tx.RollbackAsync();
            }

            Assert.Equal(2, songQueries.Count);
            Assert.Contains("\"NormalizedAlbumKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"NormalizedArtistKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            await AssertUsesReorderedIndexAsync(pg, songQueries[0], expectedRows: 3);
            await AssertNoSeqScanAsync(pg, songQueries[1], expectedRows: 3);
        }

        // 8. AlbumDedupEndpoints.Merge (two-phase lookup)
        {
            var interceptor = new SqlCaptureInterceptor();
            List<CapturedQuery> songQueries;
            await using (var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor))
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                var result = await AlbumDedupEndpoints.Merge(
                    new AlbumMergeRequest("Daft Punk", "The Discovery", "Discovery"),
                    db, new JobManager(), CancellationToken.None);

                Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
                songQueries = interceptor.Captured.Where(q => IsSongsSelect(q.Sql)).ToList();
                await tx.RollbackAsync();
            }

            Assert.Equal(2, songQueries.Count);
            Assert.Contains("\"NormalizedAlbumKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"NormalizedArtistKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            await AssertUsesReorderedIndexAsync(pg, songQueries[0], expectedRows: 3);
            await AssertNoSeqScanAsync(pg, songQueries[1], expectedRows: 3);
        }
    }

    [PostgresFact]
    public async Task MergeAndRebuild_TwoPhaseLookup_NeverLoadsHeavyColumnsForOtherArtistsOnSharedAlbumTitle()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        int[] queenIds;
        int[] bowieIds;
        await using (var seed = pg.NewContext())
        {
            var queen = new[]
            {
                SongWithAlbum("/queen/1.mp3", "Queen", "Queen", "Greatest Hits", "Bohemian Rhapsody", buildStatus: LibraryBuildStatus.Done, withHeavyText: true),
                SongWithAlbum("/queen/2.mp3", "Queen", "Queen", "Greatest Hits", "Don't Stop Me Now", buildStatus: LibraryBuildStatus.Done, withHeavyText: true),
                SongWithAlbum("/queen/3.mp3", "Queen", "Queen", "Greatest Hits", "Somebody to Love", buildStatus: LibraryBuildStatus.Done, withHeavyText: true),
            };
            var bowie = new[]
            {
                SongWithAlbum("/bowie/1.mp3", "David Bowie", "David Bowie", "Greatest Hits", "Heroes", buildStatus: LibraryBuildStatus.Done, withHeavyText: true),
                SongWithAlbum("/bowie/2.mp3", "David Bowie", "David Bowie", "Greatest Hits", "Space Oddity", buildStatus: LibraryBuildStatus.Done, withHeavyText: true),
                SongWithAlbum("/bowie/3.mp3", "David Bowie", "David Bowie", "Greatest Hits", "Starman", buildStatus: LibraryBuildStatus.Done, withHeavyText: true),
                SongWithAlbum("/bowie/4.mp3", "David Bowie", "David Bowie", "Greatest Hits", "Life on Mars", buildStatus: LibraryBuildStatus.Done, withHeavyText: true),
            };
            seed.Songs.AddRange(queen);
            seed.Songs.AddRange(bowie);

            for (var i = 0; i < 200; i++)
            {
                seed.Songs.Add(SongWithAlbum(
                    $"/noise/{i}.mp3", $"Noise Artist {i % 20}", $"Noise Artist {i % 20}",
                    $"Noise Album {i % 40}", $"Track {i}", buildStatus: LibraryBuildStatus.Done, withHeavyText: true));
            }

            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
            queenIds = queen.Select(s => s.Id).OrderBy(id => id).ToArray();
            bowieIds = bowie.Select(s => s.Id).OrderBy(id => id).ToArray();
        }

        // RebuildAlbum: only Queen's 3 songs are loaded as tracked entities; Bowie's 4 are never tracked.
        {
            var interceptor = new SqlCaptureInterceptor();
            var ownerCaller = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);
            var consolidator = new CanonicalAlbumConsolidator(
                EnrichOpts(enableCanonical: false), NullLogger<CanonicalAlbumConsolidator>.Instance);

            var result = await EnrichmentEndpoints.RebuildAlbum(
                "Queen", "Greatest Hits", db, ownerCaller, new JobManager(),
                new OnlineAvailability(), consolidator, EnrichOpts(enableCanonical: false),
                CancellationToken.None);

            Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);

            var songQueries = interceptor.Captured.Where(q => IsSongsSelect(q.Sql)).ToList();
            Assert.Equal(2, songQueries.Count);

            // Phase 1: lightweight projection filtered by NormalizedAlbumKey, no heavy text columns.
            Assert.Contains("\"NormalizedAlbumKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"NormalizedArtistKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            foreach (var heavy in HeavyTextColumns)
                Assert.DoesNotContain($"\"{heavy}\"", songQueries[0].Sql, StringComparison.Ordinal);

            // Phase 2: only the 3 matched Queen IDs are materialized as tracked entities.
            var trackedIds = db.ChangeTracker.Entries<SongMetadata>().Select(e => e.Entity.Id).OrderBy(id => id).ToArray();
            Assert.Equal(queenIds, trackedIds);
            foreach (var bowieId in bowieIds)
                Assert.DoesNotContain(bowieId, trackedIds);
        }

        // AlbumDedupEndpoints.Merge: same two-phase guarantee.
        {
            var interceptor = new SqlCaptureInterceptor();
            await using var db = pg.NewContextFor(TestCurrentUserAccessor.OwnerUser, interceptor);

            var result = await AlbumDedupEndpoints.Merge(
                new AlbumMergeRequest("Queen", "Queen's Greatest Hits", "Greatest Hits"),
                db, new JobManager(), CancellationToken.None);

            Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);

            var songQueries = interceptor.Captured.Where(q => IsSongsSelect(q.Sql)).ToList();
            Assert.Equal(2, songQueries.Count);

            Assert.Contains("\"NormalizedAlbumKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"NormalizedArtistKey\"", songQueries[0].Sql, StringComparison.Ordinal);
            foreach (var heavy in HeavyTextColumns)
                Assert.DoesNotContain($"\"{heavy}\"", songQueries[0].Sql, StringComparison.Ordinal);

            var trackedIds = db.ChangeTracker.Entries<SongMetadata>().Select(e => e.Entity.Id).OrderBy(id => id).ToArray();
            Assert.Equal(queenIds, trackedIds);
            foreach (var bowieId in bowieIds)
                Assert.DoesNotContain(bowieId, trackedIds);
        }
    }

    [Fact]
    public async Task EditionQualifiers_AndFeaturingCredits_NeverCrossMatch_OnExactAlbumPaths()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var caller = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
        await using var db = new MusicHoarderDbContext(options, caller);

        db.CanonicalAlbums.Add(new CanonicalAlbum
        {
            ArtistKey = "the weeknd",
            AlbumKey = "after hours",
            DisplayArtist = "The Weeknd",
            DisplayTitle = "After Hours",
            Status = CanonicalAlbumStatus.Fetched,
            Tracks =
            [
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "Alone Again" },
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 2, Title = "Blinding Lights" },
            ],
        });

        var standard = SongWithAlbum("/std/1.mp3", "The Weeknd", "The Weeknd", "After Hours", "Alone Again", buildStatus: LibraryBuildStatus.Done);
        var deluxe = SongWithAlbum("/dlx/1.mp3", "The Weeknd", "The Weeknd", "After Hours (Deluxe)", "Blinding Lights", buildStatus: LibraryBuildStatus.Done);
        var featured = SongWithAlbum("/feat/1.mp3", "The Weeknd feat. Ariana Grande", "The Weeknd feat. Ariana Grande", "After Hours", "Save Your Tears", buildStatus: LibraryBuildStatus.Done);
        db.Songs.AddRange(standard, deluxe, featured);
        await db.SaveChangesAsync();

        // Both standard and deluxe share NormalizedAlbumKey == "after hours";
        // featured shares NormalizedArtistKey == "the weeknd".
        Assert.Equal(standard.NormalizedAlbumKey, deluxe.NormalizedAlbumKey);
        Assert.Equal(standard.NormalizedArtistKey, featured.NormalizedArtistKey);

        // WhereInAlbumShare must return only the exact standard album/artist row.
        var shareMatches = await SharesEndpoints
            .WhereInAlbumShare(db, WellKnownUsers.OwnerId, "after hours", "the weeknd")
            .Select(s => s.Id)
            .ToListAsync();
        Assert.Equal([standard.Id], shareMatches);

        // ConsolidateAsync must match only the exact standard album/artist row (leaving deluxe & featured untouched).
        var consolidator = new CanonicalAlbumConsolidator(
            EnrichOpts(), NullLogger<CanonicalAlbumConsolidator>.Instance);
        var consolidation = await consolidator.ConsolidateAsync(db, "The Weeknd", "After Hours", CancellationToken.None);
        Assert.True(consolidation.CanonicalFound);
        Assert.Equal(1, consolidation.Matched);
        Assert.Equal(0, consolidation.Unmatched);

        // AlbumTimeline must see only the 1 standard track (Discovered 1 track).
        var timelineResult = await AlbumsEndpoints.GetAlbumTimeline("The Weeknd", "After Hours", db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(timelineResult).StatusCode);
        var timelineJson = JsonSerializer.Serialize(Assert.IsAssignableFrom<IValueHttpResult>(timelineResult).Value);
        Assert.Contains("\"TotalCount\":1", timelineJson, StringComparison.Ordinal);

        // AlbumDetail must match only the standard track (not deluxe's Blinding Lights).
        var detailResult = await AlbumsEndpoints.GetAlbumDetail(
            "The Weeknd", "After Hours", null, null, db, EnrichOpts(), GradeOpts(), CancellationToken.None, caller);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(detailResult).StatusCode);
        var detailJson = JsonSerializer.Serialize(Assert.IsAssignableFrom<IValueHttpResult>(detailResult).Value);
        Assert.Contains($"\"ownedSongId\":{standard.Id}", detailJson, StringComparison.Ordinal);
        Assert.DoesNotContain($"\"ownedSongId\":{deluxe.Id}", detailJson, StringComparison.Ordinal);
        Assert.DoesNotContain($"\"ownedSongId\":{featured.Id}", detailJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollaboratorCredits_AndCompilations_AndEditionQualifiers_ArePreservedInMergeAndRebuild()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var caller = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
        await using var db = new MusicHoarderDbContext(options, caller);

        // Collaborator credits: "Marvin Gaye" and "Marvin Gaye & Tammi Terrell" fold to the same AlbumGroupKey.
        var mgSolo = SongWithAlbum("/mg/1.mp3", "Marvin Gaye", "Marvin Gaye", "United", "Track 1", buildStatus: LibraryBuildStatus.Done);
        var mgDuo = SongWithAlbum("/mg/2.mp3", "Marvin Gaye & Tammi Terrell", "Marvin Gaye & Tammi Terrell", "United", "Track 2", buildStatus: LibraryBuildStatus.Done);
        // Edition qualifier: "United (Deluxe)" has a different AlbumGroupKey despite same NormalizedAlbumKey.
        var mgDeluxe = SongWithAlbum("/mg/3.mp3", "Marvin Gaye", "Marvin Gaye", "United (Deluxe)", "Track 3", buildStatus: LibraryBuildStatus.Done);

        // Various Artists compilation: IsCompilation = true with null AlbumArtist and individual track Artists.
        var va1 = SongWithAlbum("/va/1.mp3", null, "Artist One", "Summer Mix", "Sun 1", buildStatus: LibraryBuildStatus.Done, isCompilation: true);
        var va2 = SongWithAlbum("/va/2.mp3", "Various Artists", "Artist Two", "Summer Mix", "Sun 2", buildStatus: LibraryBuildStatus.Done, isCompilation: true);

        db.Songs.AddRange(mgSolo, mgDuo, mgDeluxe, va1, va2);
        await db.SaveChangesAsync();

        // Verify RebuildAlbum catches both Marvin Gaye spellings and excludes Deluxe.
        var consolidator = new CanonicalAlbumConsolidator(
            EnrichOpts(enableCanonical: false), NullLogger<CanonicalAlbumConsolidator>.Instance);
        var mgRebuild = await EnrichmentEndpoints.RebuildAlbum(
            "Marvin Gaye", "United", db, caller, new JobManager(),
            new OnlineAvailability(), consolidator, EnrichOpts(enableCanonical: false),
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<IStatusCodeHttpResult>(mgRebuild).StatusCode);
        Assert.Equal(LibraryBuildStatus.Pending, mgSolo.LibraryBuildStatus);
        Assert.Equal(LibraryBuildStatus.Pending, mgDuo.LibraryBuildStatus);
        Assert.Equal(LibraryBuildStatus.Done, mgDeluxe.LibraryBuildStatus);

        // Verify RebuildAlbum catches both VA compilation tracks under "Various Artists".
        var vaRebuild = await EnrichmentEndpoints.RebuildAlbum(
            "Various Artists", "Summer Mix", db, caller, new JobManager(),
            new OnlineAvailability(), consolidator, EnrichOpts(enableCanonical: false),
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<IStatusCodeHttpResult>(vaRebuild).StatusCode);
        Assert.Equal(LibraryBuildStatus.Pending, va1.LibraryBuildStatus);
        Assert.Equal(LibraryBuildStatus.Pending, va2.LibraryBuildStatus);

        // Verify AlbumDedupEndpoints.Merge rewrites both Marvin Gaye collaborator rows and leaves Deluxe untouched.
        var mergeResult = await AlbumDedupEndpoints.Merge(
            new AlbumMergeRequest("Marvin Gaye", "United (Remastered)", "United"),
            db, new JobManager(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(mergeResult).StatusCode);
        Assert.Equal("United (Remastered)", mgSolo.Album);
        Assert.Equal("United (Remastered)", mgDuo.Album);
        Assert.Equal("United (Deluxe)", mgDeluxe.Album);

        // Verify AlbumDedupEndpoints.Merge rewrites both VA compilation rows.
        var vaMerge = await AlbumDedupEndpoints.Merge(
            new AlbumMergeRequest("Various Artists", "The Summer Mix", "Summer Mix"),
            db, new JobManager(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(vaMerge).StatusCode);
        Assert.Equal("The Summer Mix", va1.Album);
        Assert.Equal("The Summer Mix", va2.Album);
    }

    [Fact]
    public async Task PunctuationOnlyAlbumTitle_ContinuesToMatch_InWhereInAlbumShare()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new MusicHoarderDbContext(options);

        var bangs1 = SongWithAlbum("/bangs/1.mp3", "!!!", "!!!", "!!!", "Me and Giuliani");
        var bangs2 = SongWithAlbum("/bangs/2.mp3", "!!!", "!!!", "!!!", "Pardon My Freedom");
        var questions = SongWithAlbum("/q/1.mp3", "!!!", "!!!", "???", "Other Album");
        db.Songs.AddRange(bangs1, bangs2, questions);
        await db.SaveChangesAsync();

        Assert.Equal(string.Empty, bangs1.NormalizedAlbumKey);
        Assert.Equal(string.Empty, bangs1.NormalizedArtistKey);
        Assert.Equal(string.Empty, questions.NormalizedAlbumKey);

        var matches = await SharesEndpoints
            .WhereInAlbumShare(db, WellKnownUsers.OwnerId, "!!!", "!!!")
            .OrderBy(s => s.Id)
            .Select(s => s.Id)
            .ToListAsync();

        Assert.Equal([bangs1.Id, bangs2.Id], matches);
    }

    private static async Task<CanonicalAlbum> SeedLibraryAsync(PostgresTestDatabase pg)
    {
        await using var seed = pg.NewContext();
        var album = new CanonicalAlbum
        {
            ArtistKey = "daft punk",
            AlbumKey = "discovery",
            DisplayArtist = "Daft Punk",
            DisplayTitle = "Discovery",
            Year = 2001,
            Status = CanonicalAlbumStatus.Fetched,
            ResolvedTrackCount = 3,
            Tracks =
            [
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "One More Time" },
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 2, Title = "Aerodynamic" },
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 3, Title = "Digital Love" },
            ],
        };
        seed.CanonicalAlbums.Add(album);

        var songs = new List<SongMetadata>(2206)
        {
            SongWithAlbum("/target/1.mp3", "Daft Punk", "Daft Punk", "Discovery", "One More Time", buildStatus: LibraryBuildStatus.Done),
            SongWithAlbum("/target/2.mp3", "Daft Punk", "Daft Punk", "Discovery", "Aerodynamic", buildStatus: LibraryBuildStatus.Done),
            SongWithAlbum("/target/3.mp3", "Daft Punk", "Daft Punk", "Discovery", "Digital Love", buildStatus: LibraryBuildStatus.Done),
            SongWithAlbum("/demo-target/1.mp3", "Daft Punk", "Daft Punk", "Discovery", "One More Time", buildStatus: LibraryBuildStatus.Done, owner: WellKnownUsers.DemoId),
            SongWithAlbum("/demo-target/2.mp3", "Daft Punk", "Daft Punk", "Discovery", "Aerodynamic", buildStatus: LibraryBuildStatus.Done, owner: WellKnownUsers.DemoId),
            SongWithAlbum("/demo-target/3.mp3", "Daft Punk", "Daft Punk", "Discovery", "Digital Love", buildStatus: LibraryBuildStatus.Done, owner: WellKnownUsers.DemoId),
        };
        for (var i = 0; i < 2000; i++)
        {
            songs.Add(SongWithAlbum(
                $"/noise/{i}.mp3",
                $"Noise Artist {i % 100}",
                $"Noise Artist {i % 100}",
                $"Noise Album {i % 200}",
                $"Noise Track {i}",
                buildStatus: LibraryBuildStatus.Done));
        }
        for (var i = 0; i < 200; i++)
        {
            songs.Add(SongWithAlbum(
                $"/demo-noise/{i}.mp3",
                $"Demo Artist {i % 20}",
                $"Demo Artist {i % 20}",
                $"Demo Album {i % 40}",
                $"Demo Track {i}",
                buildStatus: LibraryBuildStatus.Done,
                owner: WellKnownUsers.DemoId));
        }

        seed.Songs.AddRange(songs);
        await seed.SaveChangesAsync();
        await seed.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
        return album;
    }

    private static async Task AssertUsesNormalizedKeyIndexAsync(
        PostgresTestDatabase pg, CapturedQuery query, long expectedRows)
    {
        var (nodeTypes, indexNames, actualRows) = await ExplainAsync(pg, query);
        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Contains(indexNames, name => name is ReorderedIndexName or NormalizedArtistIndexName);
        Assert.Equal(expectedRows, actualRows);
    }

    private static async Task AssertUsesReorderedIndexAsync(
        PostgresTestDatabase pg, CapturedQuery query, long expectedRows)
    {
        var (nodeTypes, indexNames, actualRows) = await ExplainAsync(pg, query);
        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Contains(ReorderedIndexName, indexNames);
        Assert.Equal(expectedRows, actualRows);
    }

    private static async Task AssertNoSeqScanAsync(
        PostgresTestDatabase pg, CapturedQuery query, long expectedRows)
    {
        var (nodeTypes, _, actualRows) = await ExplainAsync(pg, query);
        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Equal(expectedRows, actualRows);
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

    private static bool IsSongsSelect(string sql) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && (sql.Contains("\nFROM \"Songs\" AS", StringComparison.Ordinal)
            || sql.Contains("EXISTS (\n    SELECT 1\n    FROM \"Songs\" AS", StringComparison.Ordinal));

    private static SongMetadata SongWithAlbum(
        string path,
        string? albumArtist,
        string? artist,
        string? album,
        string title,
        LibraryBuildStatus buildStatus = LibraryBuildStatus.Pending,
        bool isCompilation = false,
        bool withHeavyText = false,
        Guid? owner = null) => new()
        {
            OwnerUserId = owner ?? WellKnownUsers.OwnerId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = EnrichmentStatus.Matched,
            LibraryBuildStatus = buildStatus,
            AlbumArtist = albumArtist,
            Artist = artist,
            Album = album,
            Title = title,
            IsCompilation = isCompilation,
            PlainLyrics = withHeavyText ? new string('L', 4096) : null,
            SyncedLyrics = withHeavyText ? new string('S', 4096) : null,
            Fingerprint = withHeavyText ? new string('F', 1024) : null,
            LastWrittenTagsJson = withHeavyText ? "{\"album\":\"x\"}" : null,
        };

    private static IOptions<MusicEnricherOptions> EnrichOpts(bool enableCanonical = true) =>
        OptionsFactory.Create(new MusicEnricherOptions
        {
            StorageMode = StorageMode.Hosted,
            EnableCanonicalDrivenBuild = enableCanonical,
        });

    private static IOptionsMonitor<QualityGradingOptions> GradeOpts() =>
        new StaticOptionsMonitor<QualityGradingOptions>(new QualityGradingOptions());

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class OnlineAvailability : IDirectoryAvailability
    {
        public DirectoryAvailabilitySnapshot Current { get; } =
            new(true, true, "/src", "/dest", DateTime.UtcNow);
        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);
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
