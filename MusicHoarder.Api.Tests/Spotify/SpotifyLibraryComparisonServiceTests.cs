using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyLibraryComparisonServiceTests
{
    #region CompareAsync integration tests

    [Fact]
    public async Task CompareAsync_ReturnsAnnotatedLikedSongs()
    {
        await using var db = CreateDb();
        SeedTracks(db,
            ("spotify:1", "Matched Artist", "Matched Title"),
            (null, "Normalized Artist", "Normalized Title"),
            (null, "Some Artist", "Some Song"));

        var likedSongs = new SpotifyLikedSongsResponse(3, 0, 50, new[]
        {
            MakeLikedSong("spotify:1", "Matched Artist", "Matched Title"),
            MakeLikedSong("no-match", "Normalized Artist (feat. X)", "Normalized Title (2019 Remaster)"),
            MakeLikedSong("no-match-2", "Unknown", "Unknown Song"),
        });

        var stubApi = new StubSpotifyApiService(likedSongs);
        var service = CreateService(db, stubApi);

        var result = await service.CompareAsync(0, 50);

        Assert.Equal(3, result.Total);
        Assert.Equal(3, result.Items.Count);

        Assert.Equal(ComparisonMatchStatus.InLibrary, result.Items[0].MatchStatus);
        Assert.Equal(1.0, result.Items[0].MatchConfidence);

        Assert.Equal(ComparisonMatchStatus.InLibrary, result.Items[1].MatchStatus);
        Assert.Equal(0.95, result.Items[1].MatchConfidence);

        Assert.Equal(ComparisonMatchStatus.NotInLibrary, result.Items[2].MatchStatus);
        Assert.Null(result.Items[2].MatchedTrack);
    }

    [Fact]
    public async Task CompareAsync_WithMatchStatusFilter_ReturnsPagedSubset()
    {
        await using var db = CreateDb();
        SeedTracks(db,
            ("spotify:1", "Artist 1", "Title 1"),
            (null, "Artist 2", "Title 2"));

        var t0 = DateTime.UtcNow;
        db.SpotifyTrackLibraryMatches.AddRange(
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                SpotifyTrackId = "spotify:1",
                MatchStatus = (int)ComparisonMatchStatus.InLibrary,
                MatchedSongId = 1,
                MatchConfidence = 1,
                MatchedTitle = "Title 1",
                MatchedArtist = "Artist 1",
                MatchedEnrichmentStatus = "Matched",
                UpdatedAtUtc = t0,
                Source = SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyTitle = "Title 1",
                SpotifyArtist = "Artist 1",
                SpotifyAlbum = "Album",
                SpotifyDurationMs = 200000,
                SpotifyAddedAtUtc = t0,
            },
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                SpotifyTrackId = "no-id",
                MatchStatus = (int)ComparisonMatchStatus.InLibrary,
                MatchedSongId = 2,
                MatchConfidence = 0.95,
                MatchedTitle = "Title 2",
                MatchedArtist = "Artist 2",
                MatchedEnrichmentStatus = "Matched",
                UpdatedAtUtc = t0.AddMinutes(-1),
                Source = SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyTitle = "Title 2",
                SpotifyArtist = "Artist 2 (feat. X)",
                SpotifyAlbum = "Album",
                SpotifyDurationMs = 200000,
                SpotifyAddedAtUtc = t0.AddMinutes(-1),
            },
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                SpotifyTrackId = "no-id-2",
                MatchStatus = (int)ComparisonMatchStatus.NotInLibrary,
                UpdatedAtUtc = t0.AddMinutes(-2),
                Source = SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyTitle = "Unknown",
                SpotifyArtist = "Unknown",
                SpotifyAlbum = "Album",
                SpotifyDurationMs = 200000,
                SpotifyAddedAtUtc = t0.AddMinutes(-2),
            });
        await db.SaveChangesAsync();

        var liked = new SpotifyLikedSongsResponse(0, 0, 50, []);
        var stubApi = new StubSpotifyApiService(liked);
        var service = CreateService(db, stubApi);

        var inLibraryPage = await service.CompareAsync(0, 50, ComparisonMatchStatus.InLibrary);
        Assert.Equal(2, inLibraryPage.Total);
        Assert.Equal(2, inLibraryPage.Items.Count);
        Assert.All(inLibraryPage.Items, i => Assert.Equal(ComparisonMatchStatus.InLibrary, i.MatchStatus));

        var notInPage = await service.CompareAsync(0, 50, ComparisonMatchStatus.NotInLibrary);
        Assert.Equal(1, notInPage.Total);
        Assert.Single(notInPage.Items);
        Assert.Equal(ComparisonMatchStatus.NotInLibrary, notInPage.Items[0].MatchStatus);

        var paged = await service.CompareAsync(1, 1, ComparisonMatchStatus.InLibrary);
        Assert.Equal(2, paged.Total);
        Assert.Single(paged.Items);
        Assert.Equal(1, paged.Offset);
        Assert.Equal(1, paged.Limit);
    }

    [Fact]
    public async Task CompareAsync_FlagsTracksOnTheWishlist()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist 1", "Title 1")); // one track is also in the library
        SeedWishlist(db, "spotify:1", "spotify:wish");          // both wishlisted; spotify:wish isn't in library

        var likedSongs = new SpotifyLikedSongsResponse(3, 0, 50, new[]
        {
            MakeLikedSong("spotify:1", "Artist 1", "Title 1"),
            MakeLikedSong("spotify:wish", "Wishlist Artist", "Wishlist Title"),
            MakeLikedSong("spotify:none", "Other Artist", "Other Title"),
        });

        var service = CreateService(db, new StubSpotifyApiService(likedSongs));

        var result = await service.CompareAsync(0, 50);
        var byId = result.Items.ToDictionary(i => i.SpotifyId);

        Assert.True(byId["spotify:1"].IsInWishlist);     // in library AND on the wishlist
        Assert.True(byId["spotify:wish"].IsInWishlist);  // not in library but on the wishlist
        Assert.False(byId["spotify:none"].IsInWishlist); // neither
    }

    [Fact]
    public async Task CompareAsync_WithMatchStatusFilter_FlagsWishlistedTracks()
    {
        await using var db = CreateDb();
        var t0 = DateTime.UtcNow;
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SpotifyTrackId = "spotify:1",
            MatchStatus = (int)ComparisonMatchStatus.InLibrary,
            MatchedSongId = 1,
            MatchConfidence = 1,
            MatchedTitle = "Title 1",
            MatchedArtist = "Artist 1",
            MatchedEnrichmentStatus = "Matched",
            UpdatedAtUtc = t0,
            Source = SpotifyLibraryComparisonService.SourceLikedSync,
            SpotifyTitle = "Title 1",
            SpotifyArtist = "Artist 1",
            SpotifyAlbum = "Album",
            SpotifyDurationMs = 200000,
            SpotifyAddedAtUtc = t0,
        });
        SeedWishlist(db, "spotify:1");

        var service = CreateService(db, new StubSpotifyApiService(new SpotifyLikedSongsResponse(0, 0, 50, [])));

        var page = await service.CompareAsync(0, 50, ComparisonMatchStatus.InLibrary);

        Assert.True(page.Items.Single().IsInWishlist);
    }

    #endregion

    #region GetSummaryAsync integration tests

    [Fact]
    public async Task GetSummaryAsync_ReturnsCounts()
    {
        await using var db = CreateDb();
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SpotifyLikedMatchTotal = 3,
            SpotifyLikedMatchInLibrary = 2,
            SpotifyLikedMatchPossible = 0,
            SpotifyLikedMatchNotInLibrary = 1,
            SpotifyLikedMatchStatsUpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var page1 = new SpotifyLikedSongsResponse(0, 0, 50, []);
        var stubApi = new StubSpotifyApiService(page1);
        var service = CreateService(db, stubApi);

        var summary = await service.GetSummaryAsync();

        Assert.Equal(3, summary.Total);
        Assert.Equal(2, summary.InLibrary);
        Assert.Equal(0, summary.PossibleMatch);
        Assert.Equal(1, summary.NotInLibrary);
    }

    #endregion

    #region Edge cases

    [Fact]
    public async Task CompareAsync_ExcludesDeletedTracks()
    {
        await using var db = CreateDb();
        db.Songs.Add(new SongMetadata
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = "/test/deleted.mp3",
            FileSizeBytes = 1000,
            FileName = "deleted.mp3",
            Extension = ".mp3",
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            SpotifyId = "spotify:deleted",
            Artist = "Deleted Artist",
            Title = "Deleted Title",
            DeletedAtUtc = DateTime.UtcNow,
        });
        db.SaveChanges();

        var likedSongs = new SpotifyLikedSongsResponse(1, 0, 50, new[]
        {
            MakeLikedSong("spotify:deleted", "Deleted Artist", "Deleted Title"),
        });

        var stubApi = new StubSpotifyApiService(likedSongs);
        var service = CreateService(db, stubApi);

        var result = await service.CompareAsync(0, 50);

        Assert.Equal(ComparisonMatchStatus.NotInLibrary, result.Items[0].MatchStatus);
    }

    #endregion

    #region SyncLikedSongsMatchesAsync auto-like tests

    [Fact]
    public async Task SyncLikedSongsMatches_ExactMatch_AutoLikesAndEnqueuesSync()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist", "Title"));
        var songId = db.Songs.Single().Id;

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var navidrome = new RecordingLikeEnqueuer();
        var trackSync = new RecordingTrackSyncEnqueuer();
        var service = CreateService(db, new StubSpotifyApiService(liked), navidrome, trackSync);

        await service.SyncLikedSongsMatchesAsync();

        Assert.NotNull(db.Songs.Single().LikedAtUtc);
        Assert.Equal(new[] { songId }, navidrome.Enqueued);
        Assert.Equal(new[] { songId }, trackSync.Enqueued);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_NormalizedMatch_AutoLikes()
    {
        await using var db = CreateDb();
        SeedTracks(db, (null, "Drake", "God's Plan"));

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[]
        {
            MakeLikedSong("no-id", "Drake feat. Lil Wayne", "God's Plan (Official Video)"),
        });
        var navidrome = new RecordingLikeEnqueuer();
        var service = CreateService(db, new StubSpotifyApiService(liked), navidrome);

        await service.SyncLikedSongsMatchesAsync();

        Assert.NotNull(db.Songs.Single().LikedAtUtc);
        Assert.Single(navidrome.Enqueued);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_FuzzyMatch_DoesNotAutoLike()
    {
        await using var db = CreateDb();
        SeedTracks(db, (null, "Kendrik Lamar", "HUMBLE")); // misspelled → fuzzy PossibleMatch only

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("no-id", "Kendrick Lamar", "HUMBLE") });
        var navidrome = new RecordingLikeEnqueuer();
        var service = CreateService(db, new StubSpotifyApiService(liked), navidrome);

        await service.SyncLikedSongsMatchesAsync();

        Assert.Null(db.Songs.Single().LikedAtUtc);
        Assert.Empty(navidrome.Enqueued);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_NotInLibrary_DoesNotAutoLike()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:other", "Someone", "Else"));

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Nobody", "Nothing") });
        var navidrome = new RecordingLikeEnqueuer();
        var service = CreateService(db, new StubSpotifyApiService(liked), navidrome);

        await service.SyncLikedSongsMatchesAsync();

        Assert.Null(db.Songs.Single().LikedAtUtc);
        Assert.Empty(navidrome.Enqueued);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_AlreadyLiked_DoesNotReEnqueue()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist", "Title"));
        var song = db.Songs.Single();
        var likedAt = DateTime.UtcNow.AddDays(-3);
        song.LikedAtUtc = likedAt;
        await db.SaveChangesAsync();

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var navidrome = new RecordingLikeEnqueuer();
        var trackSync = new RecordingTrackSyncEnqueuer();
        var service = CreateService(db, new StubSpotifyApiService(liked), navidrome, trackSync);

        await service.SyncLikedSongsMatchesAsync();

        Assert.Equal(likedAt, db.Songs.Single().LikedAtUtc); // timestamp preserved, not bumped
        Assert.Empty(navidrome.Enqueued);                    // additive-only: no re-sync of an existing like
        Assert.Empty(trackSync.Enqueued);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_AutoLikeDisabled_DoesNotLike()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist", "Title"));

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var navidrome = new RecordingLikeEnqueuer();
        var service = CreateService(db, new StubSpotifyApiService(liked), navidrome, autoLike: false);

        await service.SyncLikedSongsMatchesAsync();

        Assert.Null(db.Songs.Single().LikedAtUtc);
        Assert.Empty(navidrome.Enqueued);
        // The comparison row is still persisted — the sweep stays comparison-capable with auto-like off.
        Assert.Equal(ComparisonMatchStatus.InLibrary, (ComparisonMatchStatus)db.SpotifyTrackLibraryMatches.Single().MatchStatus);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, false)]
    public async Task SyncLikedSongsMatches_UnlikeTheLikeMirrorHasNotSentYet_DoesNotAutoLike(bool lastSyncedLiked, bool? pendingLiked)
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist", "Title"));
        SeedLikeMirror(db, db.Songs.Single().Id, lastSyncedLiked, pendingLiked);

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var navidrome = new RecordingLikeEnqueuer();
        var service = CreateService(db, new StubSpotifyApiService(liked), navidrome);

        await service.SyncLikedSongsMatchesAsync();

        Assert.Null(db.Songs.Single().LikedAtUtc);
        Assert.Empty(navidrome.Enqueued);
    }

    [Theory]
    [InlineData(false, "me", false)]
    [InlineData(true, "me", true)]
    [InlineData(false, "an-earlier-account", true)]
    public async Task SyncLikedSongsMatches_TrackTheLikeMirrorHoldsForAnotherSongsUnlike_DoesNotAutoLikeTheMatch(
        bool otherSongLiked, string mirrorAccount, bool expectAutoLike)
    {
        await using var db = CreateDb();
        Assert.Equal(expectAutoLike, await AutoLikesWhileAnotherSongHoldsTheTrackAsync(db, otherSongLiked, mirrorAccount));
    }

    [PostgresFact]
    public async Task SyncLikedSongsMatches_TrackTheLikeMirrorHoldsForAnotherSongsUnlike_DoesNotAutoLikeTheMatch_OnPostgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        Assert.False(await AutoLikesWhileAnotherSongHoldsTheTrackAsync(db, otherSongLiked: false));
    }

    private static async Task<bool> AutoLikesWhileAnotherSongHoldsTheTrackAsync(
        MusicHoarderDbContext db, bool otherSongLiked, string mirrorAccount = "me")
    {
        SeedTracks(db, ("spotify:1", "Artist", "Title"), (null, "Artist", "Copy"));
        var copy = db.Songs.Single(s => s.Title == "Copy");
        copy.LikedAtUtc = otherSongLiked ? DateTime.UtcNow : null;
        db.SaveChanges();
        SeedLikeMirror(db, copy.Id, lastSyncedLiked: true, pendingLiked: null, mirrorAccount);
        await BackdateLikeMirrorsAsync(db);

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var service = CreateService(db, new StubSpotifyApiService(liked));

        await service.SyncLikedSongsMatchesAsync();

        return await db.Songs.AsNoTracking().Where(s => s.Title == "Title").Select(s => s.LikedAtUtc).SingleAsync() is not null;
    }

    [Fact]
    public async Task SyncLikedSongsMatches_AnotherAccountConnectedDuringTheSweep_DoesNotAutoLikeItsPage()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist", "Title"));
        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var api = new StubSpotifyApiService(liked);
        api.AfterPage = _ => api.Account = "another-account";
        var service = CreateService(db, api);

        await service.SyncLikedSongsMatchesAsync();

        Assert.Null(db.Songs.Single().LikedAtUtc);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_AccountLookupFails_StopsBeforeWritingAnyPage()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist", "Title"));
        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var service = CreateService(db, new StubSpotifyApiService(liked) { BindFails = true });

        await Assert.ThrowsAsync<HttpRequestException>(() => service.SyncLikedSongsMatchesAsync());

        Assert.Empty(db.SpotifyTrackLibraryMatches);
        Assert.Null(db.Songs.Single().LikedAtUtc);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_UnlikeTheLikeMirrorAlreadySent_AutoLikesWhenLikedOnSpotifyAgain()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("spotify:1", "Artist", "Title"));
        SeedLikeMirror(db, db.Songs.Single().Id, lastSyncedLiked: false, pendingLiked: null);

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { MakeLikedSong("spotify:1", "Artist", "Title") });
        var service = CreateService(db, new StubSpotifyApiService(liked));

        await service.SyncLikedSongsMatchesAsync();

        Assert.NotNull(db.Songs.Single().LikedAtUtc);
    }

    #endregion

    #region Liked-songs rows track what is liked now

    [Fact]
    public async Task CompareAsync_WithMatchStatusFilter_LeavesOutPlaylistTracksThatWereOnlyBrowsed()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("sp:liked", "Artist", "Liked"), ("sp:browsed", "Artist", "Browsed"));
        var api = new StubSpotifyApiService(Feed(LikedAt("sp:liked", "Artist", "Liked", Day(1))));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();

        // Opening a playlist caches a match for each of its tracks.
        await service.AttachLibraryMatchesAsync([LikedAt("sp:browsed", "Artist", "Browsed", Day(2))]);

        var page = await service.CompareAsync(0, 50, ComparisonMatchStatus.InLibrary);

        Assert.Equal(1, page.Total);
        Assert.Equal(["sp:liked"], page.Items.Select(i => i.SpotifyId));
    }

    [Fact]
    public async Task SyncLikedSongsMatches_TrackUnlikedOnSpotify_LeavesLikedViewsAndSaveDates()
    {
        await using var db = CreateDb();
        await AssertAnUnlikedTrackLeavesTheLikedViewsAndSaveDates(db);
    }

    [PostgresFact]
    public async Task SyncLikedSongsMatches_TrackUnlikedOnSpotify_LeavesLikedViewsAndSaveDates_OnPostgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContextFor(TestCurrentUserAccessor.OwnerUser);
        await AssertAnUnlikedTrackLeavesTheLikedViewsAndSaveDates(db);
    }

    private static async Task AssertAnUnlikedTrackLeavesTheLikedViewsAndSaveDates(MusicHoarderDbContext db)
    {
        SeedTracks(db, ("sp:kept", "Artist", "Kept"), ("sp:unliked", "Artist", "Unliked"));
        var keptId = db.Songs.Single(s => s.SpotifyId == "sp:kept").Id;
        var unlikedId = db.Songs.Single(s => s.SpotifyId == "sp:unliked").Id;
        var api = new StubSpotifyApiService(Feed(
            LikedAt("sp:kept", "Artist", "Kept", Day(1)),
            LikedAt("sp:unliked", "Artist", "Unliked", Day(2))));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();
        Assert.Equal(2, (await service.CompareAsync(0, 50, ComparisonMatchStatus.InLibrary)).Total);

        api.LikedSongs = Feed(LikedAt("sp:kept", "Artist", "Kept", Day(1)));
        await service.SyncLikedSongsMatchesAsync();

        var page = await service.CompareAsync(0, 50, ComparisonMatchStatus.InLibrary);
        Assert.Equal(["sp:kept"], page.Items.Select(i => i.SpotifyId));
        Assert.Equal(1, page.Total);
        var saveDates = await SpotifySaveDates.LoadAsync(db, default);
        Assert.Equal(Day(1), saveDates.SaveDateFor(keptId, "sp:kept", null));
        Assert.Null(saveDates.SaveDateFor(unlikedId, "sp:unliked", null));
    }

    [Fact]
    public async Task SyncLikedSongsMatches_SweepFailsMidway_RemovesNothing()
    {
        await using var db = CreateDb();
        var all = Enumerable.Range(0, 60).Select(i => LikedAt($"sp:{i}", "Artist", $"Song {i}", Day(i))).ToArray();
        var api = new StubSpotifyApiService(Feed(all));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();

        // The first track is unliked, but the second page never arrives.
        api.LikedSongs = Feed(all[1..]);
        api.FailAtOffset = 50;
        await Assert.ThrowsAsync<HttpRequestException>(() => service.SyncLikedSongsMatchesAsync());

        Assert.Equal(60, (await service.CompareAsync(0, 50, ComparisonMatchStatus.NotInLibrary)).Total);
        var saveDates = await SpotifySaveDates.LoadAsync(db, default);
        Assert.Equal(Day(0), saveDates.SaveDateFor(0, "sp:0", null));
    }

    [Fact]
    public async Task SyncLikedSongsMatches_FeedChangesMidSweep_KeepsTracksStillLiked()
    {
        await using var db = CreateDb();
        var all = Enumerable.Range(0, 60).Select(i => LikedAt($"sp:{i}", "Artist", $"Song {i}", Day(i))).ToArray();
        var api = new StubSpotifyApiService(Feed(all));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();

        // An unlike on page one after it was read shifts sp:50 onto page one, so the sweep never sees it.
        api.AfterPage = offset =>
        {
            if (offset == 0)
                api.LikedSongs = Feed([.. all.Where(t => t.SpotifyId != "sp:10")]);
        };
        await service.SyncLikedSongsMatchesAsync();

        var page = await service.CompareAsync(0, 50, ComparisonMatchStatus.NotInLibrary);
        Assert.Equal(60, page.Total);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_LikeAndUnlikeMidSweepKeepTheTotal_KeepsTheTrackStillLiked()
    {
        await using var db = CreateDb();
        var all = Enumerable.Range(0, 60).Select(i => LikedAt($"sp:{i}", "Artist", $"Song {i}", Day(i))).ToArray();
        var relikedTrack = LikedAt("sp:x", "Artist", "Song X", Day(100));
        var api = new StubSpotifyApiService(Feed([relikedTrack, .. all]));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();

        // sp:x is unliked after that sweep. During the next one, after page one is read, sp:10 is
        // unliked and sp:x liked again: it lands on page one, and the total stays 60.
        api.LikedSongs = Feed(all);
        api.AfterPage = offset =>
        {
            if (offset == 0)
                api.LikedSongs = Feed([relikedTrack, .. all.Where(t => t.SpotifyId != "sp:10")]);
        };
        await service.SyncLikedSongsMatchesAsync();

        var page = await service.CompareAsync(0, 100, ComparisonMatchStatus.NotInLibrary);
        Assert.Contains("sp:x", page.Items.Select(i => i.SpotifyId));
        var saveDates = await SpotifySaveDates.LoadAsync(db, default);
        Assert.Equal(Day(100), saveDates.SaveDateFor(0, "sp:x", null));
    }

    [Fact]
    public async Task SyncLikedSongsMatches_UnavailableTrackInTheFeed_StillRetiresUnlikedTracks()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("sp:kept", "Artist", "Kept"), ("sp:unliked", "Artist", "Unliked"));
        var api = new StubSpotifyApiService(Feed(
            LikedAt("sp:kept", "Artist", "Kept", Day(1)),
            LikedAt("sp:unliked", "Artist", "Unliked", Day(2))));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();

        // sp:unliked is unliked, and a track Spotify no longer offers takes its place in the feed.
        api.LikedSongs = Feed(
            LikedAt("sp:kept", "Artist", "Kept", Day(1)),
            LikedAt(Unavailable, "Artist", "Gone", Day(3)));
        await service.SyncLikedSongsMatchesAsync();

        var page = await service.CompareAsync(0, 50, ComparisonMatchStatus.InLibrary);
        Assert.Equal(["sp:kept"], page.Items.Select(i => i.SpotifyId));
    }

    [Fact]
    public async Task UpsertMatchesForTracks_SweepMarksTheTrackLikedMeanwhile_KeepsItLiked()
    {
        var databaseName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        await using var sweepDb = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(databaseName, root).Options);
        SeedTracks(sweepDb, ("sp:track", "Artist", "Track"));
        var api = new StubSpotifyApiService(Feed(LikedAt("sp:track", "Artist", "Track", Day(2))));
        var sweep = CreateService(sweepDb, api);
        await sweep.AttachLibraryMatchesAsync([LikedAt("sp:track", "Artist", "Track", Day(1))]);

        // The export has read the row as a browsed track when the sweep marks it liked.
        await using var exportDb = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(databaseName, root)
            .AddInterceptors(new BeforeFirstSave(() => sweep.SyncLikedSongsMatchesAsync()))
            .Options);
        await CreateService(exportDb, api).UpsertMatchesForTracksAsync(
            [LikedAt("sp:track", "Artist", "Track", Day(30))], SpotifyLibraryComparisonService.SourcePlaylistExport);

        await using var fresh = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(databaseName, root).Options);
        var row = await fresh.SpotifyTrackLibraryMatches.SingleAsync();
        Assert.Equal((SpotifyLibraryComparisonService.SourceLikedSync, (DateTime?)Day(2)), (row.Source, row.SpotifyAddedAtUtc));
    }

    [Fact]
    public async Task SyncLikedSongsMatches_SpotifyCannotConfirmTheUnlike_RemovesNothing()
    {
        await using var db = CreateDb();
        var api = new StubSpotifyApiService(Feed(
            LikedAt("sp:kept", "Artist", "Kept", Day(1)),
            LikedAt("sp:unliked", "Artist", "Unliked", Day(2))));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();

        api.LikedSongs = Feed(LikedAt("sp:kept", "Artist", "Kept", Day(1)));
        api.ContainsFails = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => service.SyncLikedSongsMatchesAsync());

        Assert.Equal(2, (await service.CompareAsync(0, 50, ComparisonMatchStatus.NotInLibrary)).Total);
        var saveDates = await SpotifySaveDates.LoadAsync(db, default);
        Assert.Equal(Day(2), saveDates.SaveDateFor(0, "sp:unliked", null));
    }

    [Fact]
    public async Task UpsertMatchesForTracks_PlaylistExportOfALikedTrack_KeepsItLikedWithItsSaveDate()
    {
        await using var db = CreateDb();
        SeedTracks(db, ("sp:liked", "Artist", "Liked"));
        var songId = db.Songs.Single().Id;
        var api = new StubSpotifyApiService(Feed(LikedAt("sp:liked", "Artist", "Liked", Day(1))));
        var service = CreateService(db, api);
        await service.SyncLikedSongsMatchesAsync();

        // The same track exported from a playlist carries the date it was added to that playlist.
        await service.UpsertMatchesForTracksAsync(
            [LikedAt("sp:liked", "Artist", "Liked", Day(30))], SpotifyLibraryComparisonService.SourcePlaylistExport);

        var page = await service.CompareAsync(0, 50, ComparisonMatchStatus.InLibrary);
        Assert.Equal(["sp:liked"], page.Items.Select(i => i.SpotifyId));
        var saveDates = await SpotifySaveDates.LoadAsync(db, default);
        Assert.Equal(Day(1), saveDates.SaveDateFor(songId, "sp:liked", null));
    }

    [Fact]
    public async Task UpsertMatchesForTracks_WithPreloadedTrackIndex_MatchesThreeParameterOverload()
    {
        (string? SpotifyId, string Artist, string Title)[] library =
        [
            ("sp:exact-id", "Daft Punk", "One More Time"),
            (null, "The Weeknd", "Blinding Lights"),
            (null, "Radiohead", "Paranoid Android"),
        ];

        IReadOnlyList<SpotifyTrackItem> inputTracks =
        [
            LikedAt("sp:exact-id", "Daft Punk", "One More Time", Day(1)),
            LikedAt("sp:exact-meta", "The Weeknd", "Blinding Lights", Day(2)),
            LikedAt("sp:fuzzy", "Radiohead", "Paranoid Androyd", Day(3)),
            LikedAt("sp:none", "Completely Unknown Artist", "No Such Track", Day(4)),
        ];

        var api = new StubSpotifyApiService(Feed());

        await using var baselineDb = CreateDb();
        SeedTracks(baselineDb, library);
        var baselineService = CreateService(baselineDb, api);
        var baselineResult = await baselineService.UpsertMatchesForTracksAsync(
            inputTracks, SpotifyLibraryComparisonService.SourcePlaylistExport);

        await using var preloadedDb = CreateDb();
        SeedTracks(preloadedDb, library);
        var preloadedService = CreateService(preloadedDb, api);
        var preloadedIndex = await preloadedService.LoadTrackIndexAsync();
        Assert.NotNull(preloadedIndex);

        var preloadedResult = await preloadedService.UpsertMatchesForTracksAsync(
            inputTracks, SpotifyLibraryComparisonService.SourcePlaylistExport, preloadedIndex);

        Assert.Equal(baselineResult.Count, preloadedResult.Count);
        foreach (var (spotifyId, expected) in baselineResult)
        {
            Assert.True(preloadedResult.TryGetValue(spotifyId, out var actual));
            Assert.Equal(expected, actual);
        }

        var baselineRows = await baselineDb.SpotifyTrackLibraryMatches
            .AsNoTracking()
            .OrderBy(r => r.SpotifyTrackId)
            .Select(r => new
            {
                r.SpotifyTrackId,
                r.MatchStatus,
                r.MatchedSongId,
                r.MatchConfidence,
                r.MatchedTitle,
                r.MatchedArtist,
                r.MatchedEnrichmentStatus,
                r.Source,
            })
            .ToListAsync();

        var preloadedRows = await preloadedDb.SpotifyTrackLibraryMatches
            .AsNoTracking()
            .OrderBy(r => r.SpotifyTrackId)
            .Select(r => new
            {
                r.SpotifyTrackId,
                r.MatchStatus,
                r.MatchedSongId,
                r.MatchConfidence,
                r.MatchedTitle,
                r.MatchedArtist,
                r.MatchedEnrichmentStatus,
                r.Source,
            })
            .ToListAsync();

        Assert.Equal(baselineRows, preloadedRows);

        var emptyResult = await preloadedService.UpsertMatchesForTracksAsync(
            [], SpotifyLibraryComparisonService.SourcePlaylistExport, preloadedIndex);
        Assert.Empty(emptyResult);
    }

    [Fact]
    public async Task SyncLikedSongsMatches_MultiPageWithAutoLike_ClearsChangeTrackerBetweenPages()
    {
        const int totalTracks = 150;
        const int matchedCount = 120;
        const int pageSize = 50;

        var interceptor = new RecordingChangeTrackerEntriesInterceptor();
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new MusicHoarderDbContext(options);

        var seedTracks = Enumerable.Range(0, matchedCount)
            .Select(i => ((string?)$"sp:track:{i}", $"Artist {i}", $"Title {i}"))
            .ToArray();
        SeedTracks(db, seedTracks);

        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        });
        await db.SaveChangesAsync();

        // Clear seeding state and recorded counts so only SyncLikedSongsMatchesAsync saves are measured.
        db.ChangeTracker.Clear();
        interceptor.TrackedEntryCounts.Clear();

        var feedItems = Enumerable.Range(0, totalTracks)
            .Select(i => i < matchedCount
                ? LikedAt($"sp:track:{i}", $"Artist {i}", $"Title {i}", Day(1).AddMinutes(i))
                : LikedAt($"sp:unmatched:{i}", $"Unknown Band {i}", $"Unrelated Song {i}", Day(1).AddMinutes(i)))
            .ToArray();
        var api = new StubSpotifyApiService(Feed(feedItems));
        var navidrome = new RecordingLikeEnqueuer();
        var trackSync = new RecordingTrackSyncEnqueuer();
        var service = CreateService(db, api, navidrome, trackSync, autoLike: true);

        await service.SyncLikedSongsMatchesAsync();

        // 3 pages * (1 match save + 1 auto-like save on pages with matches) + 1 SpotifySettings save.
        Assert.Equal([pageSize, pageSize, pageSize, pageSize, pageSize, 20, 1], interceptor.TrackedEntryCounts);

        var persistedMatches = await db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync();
        Assert.Equal(totalTracks, persistedMatches.Count);
        Assert.Equal(matchedCount, persistedMatches.Count(m => m.MatchStatus == (int)ComparisonMatchStatus.InLibrary));
        Assert.Equal(totalTracks - matchedCount, persistedMatches.Count(m => m.MatchStatus == (int)ComparisonMatchStatus.NotInLibrary));

        var settings = await db.SpotifySettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleAsync();
        Assert.Equal(totalTracks, settings.SpotifyLikedMatchTotal);
        Assert.Equal(matchedCount, settings.SpotifyLikedMatchInLibrary);
        Assert.Equal(0, settings.SpotifyLikedMatchPossible);
        Assert.Equal(totalTracks - matchedCount, settings.SpotifyLikedMatchNotInLibrary);
        Assert.NotNull(settings.SpotifyLikedMatchStatsUpdatedAtUtc);

        var likedSongs = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.LikedAtUtc != null)
            .ToListAsync();
        Assert.Equal(matchedCount, likedSongs.Count);
        Assert.Equal(matchedCount, navidrome.Enqueued.Count);
        Assert.Equal(matchedCount, trackSync.Enqueued.Count);
    }

    private static DateTime Day(int n) => new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(n);

    private static SpotifyTrackItem LikedAt(string spotifyId, string artist, string title, DateTime addedAt) =>
        new(spotifyId, title, artist, "Album", null, 200000, addedAt);

    private static SpotifyLikedSongsResponse Feed(params SpotifyTrackItem[] items) => new(items.Length, 0, 50, items);

    /// <summary>The id of a feed entry Spotify no longer offers: it holds a place but has no track.</summary>
    private const string Unavailable = "";

    private sealed class RecordingChangeTrackerEntriesInterceptor : SaveChangesInterceptor
    {
        public List<int> TrackedEntryCounts { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not null)
                TrackedEntryCounts.Add(eventData.Context.ChangeTracker.Entries().Count());
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class BeforeFirstSave(Func<Task> action) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await action();
            }
            return result;
        }
    }

    #endregion

    #region Helpers

    private static void SeedLikeMirror(
        MusicHoarderDbContext db, int songId, bool lastSyncedLiked, bool? pendingLiked, string account = "me")
    {
        db.SpotifyLikeMirrors.Add(new SpotifyLikeMirror
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SongId = songId,
            SpotifyAccountId = account,
            SpotifyTrackId = "spotify:1",
            LastSyncedLiked = lastSyncedLiked,
            PendingLiked = pendingLiked,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    /// <summary>Rows written before the page is read, as a mirror sweep before the import would leave them.</summary>
    private static async Task BackdateLikeMirrorsAsync(MusicHoarderDbContext db)
    {
        foreach (var row in db.SpotifyLikeMirrors)
            row.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-5);
        await db.SaveChangesAsync();
    }

    private static SpotifyTrackItem MakeLikedSong(string spotifyId, string artist, string title) =>
        new(spotifyId, title, artist, "Album", null, 200000, DateTime.UtcNow);

    private static MusicHoarderDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private static void SeedTracks(MusicHoarderDbContext db, params (string? spotifyId, string artist, string title)[] tracks)
    {
        for (var i = 0; i < tracks.Length; i++)
        {
            var (spotifyId, artist, title) = tracks[i];
            db.Songs.Add(new SongMetadata
            {
                OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                SourcePath = $"/test/track{i}.mp3",
                FileSizeBytes = 1000 + i,
                FileName = $"track{i}.mp3",
                Extension = ".mp3",
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                SpotifyId = spotifyId,
                Artist = artist,
                Title = title,
            });
        }
        db.SaveChanges();
    }

    private static void SeedWishlist(MusicHoarderDbContext db, params string[] spotifyTrackIds)
    {
        foreach (var id in spotifyTrackIds)
        {
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                SpotifyTrackId = id,
                Title = "Wishlisted",
                Artist = "Wishlisted",
                DurationMs = 200000,
                Status = WishlistItemStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            });
        }
        db.SaveChanges();
    }

    private static SpotifyLibraryComparisonService CreateService(
        MusicHoarderDbContext db,
        ISpotifyApiService spotifyApi,
        INavidromeLikeEnqueuer? navidrome = null,
        ITrackSyncEnqueuer? trackSync = null,
        bool autoLike = true)
    {
        var scopeFactory = new TestScopeFactory(db);
        var logger = NullLogger<SpotifyLibraryComparisonService>.Instance;
        var options = Microsoft.Extensions.Options.Options.Create(new SpotifyOptions { AutoLikeMatchedSongs = autoLike });
        return new SpotifyLibraryComparisonService(
            spotifyApi,
            scopeFactory,
            new TestOwnerLookupService(),
            navidrome ?? new RecordingLikeEnqueuer(),
            trackSync ?? new RecordingTrackSyncEnqueuer(),
            options,
            logger);
    }

    private sealed class RecordingLikeEnqueuer : INavidromeLikeEnqueuer
    {
        public List<int> Enqueued { get; } = [];
        public void TryEnqueue(int songId, Guid ownerUserId) => Enqueued.Add(songId);
    }

    private sealed class RecordingTrackSyncEnqueuer : ITrackSyncEnqueuer
    {
        public List<int> Enqueued { get; } = [];
        public void TryEnqueue(int songId, Guid ownerUserId) => Enqueued.Add(songId);
    }

    private sealed class StubSpotifyApiService(SpotifyLikedSongsResponse likedSongs) : ISpotifyApiService
    {
        /// <summary>The liked-songs feed served from now on. Tests swap it to like or unlike tracks.</summary>
        public SpotifyLikedSongsResponse LikedSongs { get; set; } = likedSongs;

        /// <summary>When set, reading the page at this offset throws, as a Spotify outage would.</summary>
        public int? FailAtOffset { get; set; }

        /// <summary>Runs after each page is served, so a test can change the feed mid-sweep.</summary>
        public Action<int>? AfterPage { get; set; }

        /// <summary>When set, asking whether tracks are liked throws, as a Spotify outage would.</summary>
        public bool ContainsFails { get; set; }

        /// <summary>The account the stored token belongs to. Tests swap it to reconnect another account.</summary>
        public string Account { get; set; } = "me";

        /// <summary>When set, reading the account the token belongs to throws, as a Spotify outage would.</summary>
        public bool BindFails { get; set; }

        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default) =>
            BindFails
                ? throw new HttpRequestException("Spotify is down")
                : Task.FromResult<ISpotifyLibraryWriter>(new LikedFeedLibrary(this));

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
        {
            if (offset == FailAtOffset)
                throw new HttpRequestException("Spotify is down");
            // Like the real parser, an unavailable entry keeps its place in the feed but is left out of the page.
            var items = LikedSongs.Items.Skip(offset).Take(limit).Where(t => t.SpotifyId != Unavailable).ToList();
            var page = new SpotifyLikedSongsResponse(LikedSongs.Total, offset, limit, items);
            AfterPage?.Invoke(offset);
            return Task.FromResult(page);
        }

        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) =>
            Task.FromResult(new SpotifyPlaylistsResponse(Array.Empty<SpotifyPlaylistItem>()));

        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default) =>
            Task.FromResult(new SpotifyPlaylistTracksResponse(0, 0, 50, Array.Empty<SpotifyTrackItem>()));

        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default) =>
            Task.FromResult(new SpotifyPlaylistLookupResult(false, null, true, "not found"));
    }

    /// <summary>Answers from the stub's liked feed as it is when asked.</summary>
    private sealed class LikedFeedLibrary(StubSpotifyApiService api) : ISpotifyLibraryWriter
    {
        public string AccountId { get; } = api.Account;

        public Task<IReadOnlyList<bool>> ContainsAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            if (api.ContainsFails)
                throw new HttpRequestException("Spotify is down");
            var liked = api.LikedSongs.Items.Select(t => t.SpotifyId).ToHashSet(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<bool>>(trackIds.Select(liked.Contains).ToList());
        }

        public Task SaveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RemoveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class TestScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new TestScope(new TestServiceProvider(db));
    }

    private sealed class TestScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;
        public void Dispose() { }
    }

    private sealed class TestServiceProvider(MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(MusicHoarderDbContext) ? db : null;
    }

    #endregion
}
