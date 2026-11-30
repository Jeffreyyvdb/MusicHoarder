using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Download;

public class AlbumCompletionSweepTests
{
    private const string Artist = "Daft Punk";
    private const string Album = "Discovery";

    // ── The happy path ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_OwningOneTrack_QueuesTheRest()
    {
        await using var db = NewContext();
        var canonical = AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(2, result.TracksQueued);
        Assert.Equal(1, result.AlbumsExamined);
        Assert.Equal(1, result.AlbumsFilled);
        Assert.Null(result.IdleReason);
        var items = await db.WishlistItems.IgnoreQueryFilters().OrderBy(w => w.Title).ToListAsync();
        Assert.Equal(["Three", "Two"], items.Select(i => i.Title));
        Assert.All(items, i =>
        {
            Assert.Equal(WishlistItemOrigin.AlbumCompletion, i.Origin);
            Assert.Equal(canonical.Id, i.CanonicalAlbumId);
            Assert.Equal(WishlistItemStatus.Pending, i.Status);
            Assert.Equal(Artist, i.Artist);
            Assert.Equal(Album, i.Album);
            // "When the owner saved it on Spotify" — and they never did. Left null on purpose; the
            // Origin discriminator is what orders the download queue.
            Assert.Null(i.SpotifyAddedAtUtc);
            Assert.Null(i.WishlistSourceId);
        });

        var marker = await db.AlbumCompletionStates.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(AlbumCompletionStatus.Filled, marker.Status);
        Assert.Equal(2, marker.EnqueuedTrackCount);
        Assert.NotNull(marker.NextSweepAfterUtc);
    }

    [Fact]
    public async Task Sweep_StampsResolvedSpotifyIdsOnQueuedTracks()
    {
        // Without an id the lossless provider can't acquire the track and the fill drops to the lossy
        // floor — the whole point of resolving the canonical tracklist against Spotify.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        var resolver = new StubIdentityResolver(("Two", "spotify-two"));
        await CreateSweep(db, identityResolver: resolver).SweepAsync(CancellationToken.None);

        var items = await db.WishlistItems.IgnoreQueryFilters().ToListAsync();
        Assert.Equal("spotify-two", items.Single(i => i.Title == "Two").SpotifyTrackId);
        // Unidentified tracks are still queued — they just fall through the chain as before.
        Assert.Null(items.Single(i => i.Title == "Three").SpotifyTrackId);
    }

    [Fact]
    public async Task Sweep_SpotifyIdAlreadyOnAnotherItem_LeavesTheFillItemUnidentified()
    {
        // One wishlist row per (owner, Spotify track) is a unique index, so a fill track that resolves
        // to something the owner already wishlisted must yield rather than collide.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SpotifyTrackId = "spotify-two",
            Title = "Two",
            Artist = Artist,
            Status = WishlistItemStatus.Failed,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var resolver = new StubIdentityResolver(("Two", "spotify-two"));
        await CreateSweep(db, identityResolver: resolver).SweepAsync(CancellationToken.None);

        var queued = await db.WishlistItems
            .IgnoreQueryFilters()
            .SingleAsync(w => w.Origin == WishlistItemOrigin.AlbumCompletion);
        Assert.Equal("Two", queued.Title);
        Assert.Null(queued.SpotifyTrackId);
    }

    [Fact]
    public async Task Sweep_OwningEveryTrack_QueuesNothingAndMarksNothingMissing()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        db.Songs.Add(Song("/b.mp3", Artist, Album, title: "Two", track: 2));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);

        var marker = await db.AlbumCompletionStates.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(AlbumCompletionStatus.NothingMissing, marker.Status);
    }

    [Fact]
    public async Task Sweep_UnmatchedFileInTheFolder_StillCountsAsOwned()
    {
        // The trigger needs one Matched song, but every live file in the group feeds the owned-track
        // matcher — an unmatched file is still on disk and must not be re-downloaded.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        var pending = Song("/b.mp3", Artist, Album, title: "Two", track: 2);
        pending.EnrichmentStatus = EnrichmentStatus.Pending;
        db.Songs.Add(pending);
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
    }

    // ── Gates ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_FeatureDisabled_DoesNothing()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db, runtimeEnabled: false).SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Sweep_WishlistDownloadsDisabled_DoesNothing()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        var sweep = CreateSweep(db, configure: o => o.EnableWishlistDownloads = false);
        Assert.Equal(0, (await sweep.SweepAsync(CancellationToken.None)).TracksQueued);
    }

    [Fact]
    public async Task Sweep_CanonicalAlbumNotFetched_IsSkipped()
    {
        await using var db = NewContext();
        var canonical = AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        canonical.Status = CanonicalAlbumStatus.Pending;
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Empty(await db.AlbumCompletionStates.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Sweep_DemoTenant_IsExcluded()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        var demoSong = Song("/a.mp3", Artist, Album, title: "One", track: 1);
        demoSong.OwnerUserId = TestUsers.DemoId;
        db.Songs.Add(demoSong);
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
    }

    [Fact]
    public async Task Sweep_MinOwnedTracksNotMet_IsSkipped()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        var sweep = CreateSweep(db, configure: o => o.AlbumCompletionMinCanonicalTracks = 99);
        Assert.Equal(0, (await sweep.SweepAsync(CancellationToken.None)).TracksQueued);

        var marker = await db.AlbumCompletionStates.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(AlbumCompletionStatus.Skipped, marker.Status);
        Assert.Equal(AlbumCompletionEligibility.ReasonTooFewCanonicalTracks, marker.SkipReason);
    }

    // ── Compilation / Various Artists ──────────────────────────────────────────

    [Fact]
    public async Task Sweep_VariousArtistsAlbumArtist_IsSkipped()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, "Various Artists", "Now 42", "One", "Two", "Three");
        var song = Song("/a.mp3", "Various Artists", "Now 42", title: "One", track: 1);
        song.IsCompilation = true;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        await AssertSkipped(db, AlbumCompletionEligibility.ReasonVariousArtists);
    }

    [Fact]
    public async Task Sweep_CompilationWithNoAlbumArtist_IsSkipped()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, "Some Artist", "Soundtrack", "One", "Two", "Three");
        var song = Song("/a.mp3", null, "Soundtrack", title: "One", track: 1, artist: "Some Artist");
        song.IsCompilation = true;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        await AssertSkipped(db, AlbumCompletionEligibility.ReasonVariousArtists);
    }

    [Fact]
    public async Task Sweep_CanonicalDisplayArtistIsVaSentinel_IsSkipped()
    {
        // Local tags say a real artist; the reconciled providers say VA. Trust the providers.
        await using var db = NewContext();
        AddCanonicalAlbumAs(db, Artist, "Mixtape", "VA", "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", Artist, "Mixtape", title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        await AssertSkipped(db, AlbumCompletionEligibility.ReasonVariousArtists);
    }

    [Fact]
    public async Task Sweep_CompilationReleaseType_IsSkipped()
    {
        // A single-artist greatest-hits with a clean album artist: only the release-group type gives it away.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, "Greatest Hits", "One", "Two", "Three");
        var song = Song("/a.mp3", Artist, "Greatest Hits", title: "One", track: 1);
        song.ReleaseTypes = "album;compilation";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        await AssertSkipped(db, AlbumCompletionEligibility.ReasonCompilationReleaseType);
    }

    [Fact]
    public async Task Sweep_ShatteredCompilation_IsSkippedOnArtistMismatch()
    {
        // The nastiest case: a compilation ingested with no album artist groups by *track* artist, so it
        // looks like a plausible single-artist album with one owned track. Without the artist-mismatch
        // guard the whole compilation would be queued once per contributor, each track searched under
        // the wrong name.
        await using var db = NewContext();
        AddCanonicalAlbumAs(db, "Contributor One", "Big Sampler", "Various Artists", "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", null, "Big Sampler", title: "One", track: 1, artist: "Contributor One"));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        // The VA sentinel on the canonical row catches this one first, which is the same outcome by a
        // stronger signal; the mismatch guard is what covers a non-sentinel wrong artist.
        var marker = await db.AlbumCompletionStates.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(AlbumCompletionStatus.Skipped, marker.Status);
    }

    [Fact]
    public async Task Sweep_DifferentArtistSameAlbumTitle_IsSkippedOnArtistMismatch()
    {
        // The keys match (that is how the join found each other), but the reconciled album turns out to
        // describe a different act entirely — a title collision, not this owner's record.
        await using var db = NewContext();
        AddCanonicalAlbumAs(db, "Wrong Band", "Crossroads", "Completely Different Ensemble",
            "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", "Wrong Band", "Crossroads", title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        await AssertSkipped(db, AlbumCompletionEligibility.ReasonArtistMismatch);
    }

    [Fact]
    public async Task Sweep_CanonicalAlbumDescribingADifferentAlbum_IsSkippedOnAlbumMismatch()
    {
        // The prod case: Kanye West's unreleased "CHIRAQ" matched to a cumbia record, and the split-album
        // heal had already given the owned tracks that record's artist — so only the title gives it away.
        await using var db = NewContext();
        AddCanonicalAlbumAs(db, "Rigo Dominguez Y Su Grupo Audaz", "CHIRAQ", "Rigo Dominguez y Su Grupo Audaz",
            "Macumba", "La Morena", "Ni Juana la Cubana");
        db.CanonicalAlbums.Local.Single().DisplayTitle = "20 Éxitos Bailables";
        db.Songs.Add(Song("/a.mp3", "Rigo Dominguez Y Su Grupo Audaz", "CHIRAQ", title: "Awesome", track: 3,
            artist: "Kanye West"));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        await AssertSkipped(db, AlbumCompletionEligibility.ReasonAlbumMismatch);
    }

    [Fact]
    public async Task Sweep_ShortArtistNameInsideAnother_IsSkippedOnArtistMismatch()
    {
        // Partial fuzzy matching found rapper Ka inside "Vea Kaiser", the reader of a German audiobook.
        await using var db = NewContext();
        AddCanonicalAlbumAs(db, "KA", "Die Man", "Vea Kaiser", "Kapitel 1", "Kapitel 2", "Kapitel 3");
        db.Songs.Add(Song("/a.mp3", "KA", "Die Man", title: "Kapitel 1", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        await AssertSkipped(db, AlbumCompletionEligibility.ReasonArtistMismatch);
    }

    // ── Throttles ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_RespectsAlbumsPerSweep()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, "First", "One", "Two");
        AddCanonicalAlbum(db, Artist, "Second", "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, "First", title: "One", track: 1));
        db.Songs.Add(Song("/b.mp3", Artist, "Second", title: "One", track: 1));
        await db.SaveChangesAsync();

        var sweep = CreateSweep(db, configure: o => o.AlbumCompletionAlbumsPerSweep = 1);
        Assert.Equal(1, (await sweep.SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Single(await db.AlbumCompletionStates.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Sweep_RespectsMaxTracksPerAlbum()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three", "Four", "Five");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        var sweep = CreateSweep(db, configure: o => o.AlbumCompletionMaxTracksPerAlbum = 2);
        Assert.Equal(2, (await sweep.SweepAsync(CancellationToken.None)).TracksQueued);
    }

    [Fact]
    public async Task Sweep_AtPendingCeiling_ShortCircuits()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Origin = WishlistItemOrigin.AlbumCompletion,
            Status = WishlistItemStatus.Pending,
            Title = "Unrelated",
            Artist = "Someone",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var sweep = CreateSweep(db, configure: o => o.AlbumCompletionMaxPendingItems = 1);
        Assert.Equal(0, (await sweep.SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Empty(await db.AlbumCompletionStates.IgnoreQueryFilters().ToListAsync());
    }

    // ── Idempotence, tombstones and revisits ───────────────────────────────────

    [Fact]
    public async Task Sweep_RunTwice_DoesNotRequeue()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(2, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Theory]
    [InlineData(WishlistItemStatus.Failed)]
    [InlineData(WishlistItemStatus.NotFound)]
    [InlineData(WishlistItemStatus.Downloaded)]
    [InlineData(WishlistItemStatus.SkippedOwned)]
    public async Task Sweep_TerminalItemForTrack_IsNotRequeued(WishlistItemStatus status)
    {
        // Failed/NotFound are terminal — nothing resets them — so they double as permanent tombstones.
        await using var db = NewContext();
        var canonical = AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Origin = WishlistItemOrigin.AlbumCompletion,
            CanonicalAlbumId = canonical.Id,
            Status = status,
            Title = "Two",
            Artist = Artist,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
    }

    [Fact]
    public async Task Sweep_SkippedAlbum_GetsNoRevisitTimer()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, "Various Artists", "Now 42", "One", "Two", "Three");
        var song = Song("/a.mp3", "Various Artists", "Now 42", title: "One", track: 1);
        song.IsCompilation = true;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        await CreateSweep(db).SweepAsync(CancellationToken.None);

        var marker = await db.AlbumCompletionStates.IgnoreQueryFilters().SingleAsync();
        Assert.Null(marker.NextSweepAfterUtc);
    }

    [Fact]
    public async Task Sweep_CanonicalRefetchedSinceLastSweep_LooksAgain()
    {
        await using var db = NewContext();
        var canonical = AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(1, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);

        // A later edition turns up on re-fetch. The revisit timer hasn't come due, but a fresh fetch
        // must override it.
        canonical.Tracks.Add(new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 3, Title = "Three" });
        canonical.FetchedAtUtc = DateTime.UtcNow.AddMinutes(5);
        await db.SaveChangesAsync();

        Assert.Equal(1, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Equal(2, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Sweep_TrackSharedByTwoEditions_IsQueuedOnce()
    {
        // A recording belongs to as many CanonicalAlbum rows as it has editions, and each of those
        // albums tombstones only its own wishlist items. Without a claim spanning albums, one pass
        // queues every shared track twice and the downloader fetches two copies minutes apart.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, "Discovery", "One", "Two", "Three");
        AddCanonicalAlbum(db, Artist, "Discovery Collectors Edition", "One", "Two", "Three", "Bonus");
        db.Songs.Add(Song("/a.mp3", Artist, "Discovery", title: "One", track: 1));
        db.Songs.Add(Song("/b.mp3", Artist, "Discovery Collectors Edition", title: "One", track: 1));
        await db.SaveChangesAsync();

        await CreateSweep(db).SweepAsync(CancellationToken.None);

        // Two and Three are queued once between the two editions; the deluxe's own extra track still is.
        var titles = await db.WishlistItems.IgnoreQueryFilters().Select(w => w.Title).ToListAsync();
        Assert.Equal(["Bonus", "Three", "Two"], titles.OrderBy(t => t));
    }

    [Fact]
    public async Task Sweep_TrackInFlightForAnotherEdition_IsNotQueuedAgainOnALaterPass()
    {
        // The same collision across two passes rather than within one: the first edition's items are
        // committed and still Pending, so the second edition must read them as covering the slot.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, "Discovery", "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, "Discovery", title: "One", track: 1));
        await db.SaveChangesAsync();
        Assert.Equal(1, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);

        // The deluxe turns up later, overlapping the album already being filled.
        AddCanonicalAlbum(db, Artist, "Discovery Collectors Edition", "One", "Two");
        db.Songs.Add(Song("/b.mp3", Artist, "Discovery Collectors Edition", title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(0, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        Assert.Equal(1, await db.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Theory]
    [InlineData(WishlistItemStatus.Failed)]
    [InlineData(WishlistItemStatus.NotFound)]
    public async Task Sweep_AnotherEditionsAttemptFailed_DoesNotBlockThisOne(WishlistItemStatus status)
    {
        // The cross-album claim covers acquisitions in flight, not attempts that came up empty. A
        // failure under one edition's artist/title must leave the sibling free to try.
        await using var db = NewContext();
        var other = AddCanonicalAlbum(db, Artist, "Discovery Collectors Edition", "One", "Two");
        AddCanonicalAlbum(db, Artist, "Discovery", "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, "Discovery", title: "One", track: 1));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Origin = WishlistItemOrigin.AlbumCompletion,
            CanonicalAlbumId = other.Id,
            Status = status,
            Title = "Two",
            Artist = Artist,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var queued = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.Status == WishlistItemStatus.Pending)
            .ToListAsync();
        Assert.Empty(queued);

        await CreateSweep(db).SweepAsync(CancellationToken.None);

        var pending = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.Status == WishlistItemStatus.Pending)
            .Select(w => w.Title)
            .ToListAsync();
        Assert.Equal(["Two"], pending);
    }

    [Fact]
    public async Task Sweep_AnotherEditionsFailedRowWithScheduledRetry_StillClaimsTheSlot()
    {
        // A Failed row that is waiting for its automatic retry is still an acquisition in flight —
        // the sibling edition must not queue a second copy of the same track underneath it.
        await using var db = NewContext();
        var other = AddCanonicalAlbum(db, Artist, "Discovery Collectors Edition", "One", "Two");
        AddCanonicalAlbum(db, Artist, "Discovery", "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, "Discovery", title: "One", track: 1));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Origin = WishlistItemOrigin.AlbumCompletion,
            CanonicalAlbumId = other.Id,
            Status = WishlistItemStatus.Failed,
            NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(30),
            Title = "Two",
            Artist = Artist,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(0, await db.WishlistItems.IgnoreQueryFilters().CountAsync(w => w.Status == WishlistItemStatus.Pending));
    }

    [Fact]
    public async Task Sweep_SameTitleByADifferentArtist_IsStillQueued()
    {
        // The claim is keyed on artist as well as title, so two artists' "Intro" stay separate tracks.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "Intro", "Two");
        AddCanonicalAlbum(db, "Justice", "Cross", "Intro", "Genesis");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "Two", track: 2));
        db.Songs.Add(Song("/b.mp3", "Justice", "Cross", title: "Genesis", track: 2));
        await db.SaveChangesAsync();

        await CreateSweep(db).SweepAsync(CancellationToken.None);

        var items = await db.WishlistItems.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("Intro", i.Title));
        Assert.Equal([Artist, "Justice"], items.Select(i => i.Artist).OrderBy(a => a));
    }

    // ── Track-level filters ────────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_ContestedTrack_IsSkippedByDefault()
    {
        await using var db = NewContext();
        var canonical = AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        canonical.Tracks.Add(new CanonicalAlbumTrack
        {
            DiscNumber = 1, TrackNumber = 3, Title = "Bonus Phantom", IsContested = true,
        });
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(1, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("Two", item.Title);
    }

    [Fact]
    public async Task Sweep_BlankTitledTrack_IsSkipped()
    {
        await using var db = NewContext();
        var canonical = AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        canonical.Tracks.Add(new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 3, Title = "  " });
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(1, (await CreateSweep(db).SweepAsync(CancellationToken.None)).TracksQueued);
    }

    // ── Idle reasons ───────────────────────────────────────────────────────────
    // A zero result is normal, so it has to say which kind of zero it is — that's the difference
    // between "working, nothing to do" and "apparently broken".

    [Fact]
    public async Task Sweep_Disabled_SaysSo()
    {
        await using var db = NewContext();
        var result = await CreateSweep(db, runtimeEnabled: false).SweepAsync(CancellationToken.None);

        Assert.Equal(AlbumCompletionSweepResult.IdleDisabled, result.IdleReason);
    }

    [Fact]
    public async Task Sweep_DownloadsDisabled_SaysSo()
    {
        await using var db = NewContext();
        var sweep = CreateSweep(db, configure: o => o.EnableWishlistDownloads = false);

        Assert.Equal(
            AlbumCompletionSweepResult.IdleDownloadsDisabled,
            (await sweep.SweepAsync(CancellationToken.None)).IdleReason);
    }

    [Fact]
    public async Task Sweep_AtCeiling_SaysSo()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Origin = WishlistItemOrigin.AlbumCompletion,
            Status = WishlistItemStatus.Pending,
            Title = "Queued",
            Artist = "Someone",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var sweep = CreateSweep(db, configure: o => o.AlbumCompletionMaxPendingItems = 1);

        Assert.Equal(
            AlbumCompletionSweepResult.IdleAtPendingCeiling,
            (await sweep.SweepAsync(CancellationToken.None)).IdleReason);
    }

    [Fact]
    public async Task Sweep_MatchedSongsButNoCanonicalAlbumYet_SaysSoRatherThanNothingToDo()
    {
        // The case a young library actually hits, and the one that first shipped with a misleading
        // message: songs are matched but CanonicalAlbumFetchService hasn't caught up. "Try again
        // shortly" is the honest answer — "everything has been checked recently" is a lie, since
        // nothing has been checked at all.
        await using var db = NewContext();
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        Assert.Equal(
            AlbumCompletionSweepResult.IdleNoCanonicalAlbums,
            (await CreateSweep(db).SweepAsync(CancellationToken.None)).IdleReason);
    }

    [Fact]
    public async Task Sweep_SongsPresentButNoneEnriched_SaysCatalogNotReady()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        var pending = Song("/a.mp3", Artist, Album, title: "One", track: 1);
        pending.EnrichmentStatus = EnrichmentStatus.Pending;
        db.Songs.Add(pending);
        await db.SaveChangesAsync();

        Assert.Equal(
            AlbumCompletionSweepResult.IdleNoCanonicalAlbums,
            (await CreateSweep(db).SweepAsync(CancellationToken.None)).IdleReason);
    }

    [Fact]
    public async Task Sweep_EmptyLibrary_SaysSo()
    {
        await using var db = NewContext();

        Assert.Equal(
            AlbumCompletionSweepResult.IdleLibraryEmpty,
            (await CreateSweep(db).SweepAsync(CancellationToken.None)).IdleReason);
    }

    [Fact]
    public async Task Sweep_EverythingSweptRecently_SaysNoCandidates()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two");
        db.Songs.Add(Song("/a.mp3", Artist, Album, title: "One", track: 1));
        await db.SaveChangesAsync();

        await CreateSweep(db).SweepAsync(CancellationToken.None);
        var second = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(AlbumCompletionSweepResult.IdleNoCandidates, second.IdleReason);
    }

    [Fact]
    public async Task Sweep_CountsSkippedAndCompleteAlbumsSeparately()
    {
        // Drives the "checked N, nothing to queue — 1 already complete, 1 skipped" message.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, "Complete One", "One", "Two");
        db.Songs.Add(Song("/a1.mp3", Artist, "Complete One", title: "One", track: 1));
        db.Songs.Add(Song("/a2.mp3", Artist, "Complete One", title: "Two", track: 2));

        AddCanonicalAlbum(db, "Various Artists", "Sampler", "One", "Two", "Three");
        var comp = Song("/b.mp3", "Various Artists", "Sampler", title: "One", track: 1);
        comp.IsCompilation = true;
        db.Songs.Add(comp);
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(0, result.TracksQueued);
        Assert.Equal(2, result.AlbumsExamined);
        Assert.Equal(1, result.AlbumsSkipped);
        Assert.Equal(1, result.AlbumsAlreadyComplete);
        Assert.Null(result.IdleReason);
    }

    // ── Playlist subscriptions ─────────────────────────────────────────────────

    [Theory]
    [InlineData(WishlistSourceType.Playlist)]
    [InlineData(WishlistSourceType.SpotifyArchivePlaylist)]
    [InlineData(WishlistSourceType.DeezerPlaylist)]
    [InlineData(WishlistSourceType.YouTubePlaylist)]
    public async Task Sweep_TrackDownloadedOnlyForAPlaylist_DoesNotFillItsAlbum(WishlistSourceType sourceType)
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        var song = Song("/downloads/one.mp3", Artist, Album, title: "One", track: 1);
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        LinkToSource(db, song, sourceType);
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(0, result.TracksQueued);
        Assert.Equal(AlbumCompletionSweepResult.IdleNoCandidates, result.IdleReason);
        Assert.Empty(await db.AlbumCompletionStates.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Sweep_PlaylistTrackLikedHere_FillsItsAlbum()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        var song = Song("/downloads/one.mp3", Artist, Album, title: "One", track: 1);
        song.LikedAtUtc = DateTime.UtcNow;
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        LinkToSource(db, song, WishlistSourceType.Playlist);
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(2, result.TracksQueued);
    }

    [Fact]
    public async Task Sweep_PlaylistTrackLaterLikedOnSpotify_FillsItsAlbum()
    {
        // The playlist synced first, so the wishlist item stays credited to it; the like shows up only
        // in the liked-songs match cache.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        var song = Song("/downloads/one.mp3", Artist, Album, title: "One", track: 1);
        song.SpotifyId = "spotify-one";
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        LinkToSource(db, song, WishlistSourceType.Playlist);
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SpotifyTrackId = "spotify-one",
            Source = MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceLikedSync,
            SpotifyAddedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(2, result.TracksQueued);
    }

    [Fact]
    public async Task Sweep_TrackDownloadedFromLikedSongs_FillsItsAlbum()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        var song = Song("/downloads/one.mp3", Artist, Album, title: "One", track: 1);
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        LinkToSource(db, song, WishlistSourceType.LikedSongs);
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(2, result.TracksQueued);
    }

    [Fact]
    public async Task Sweep_LocalFileThatIsAlsoOnAPlaylist_FillsItsAlbum()
    {
        // The playlist found it already here (SkippedOwned); it did not bring it.
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        var song = Song("/src/one.mp3", Artist, Album, title: "One", track: 1);
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        LinkToSource(db, song, WishlistSourceType.Playlist, WishlistItemStatus.SkippedOwned);
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(2, result.TracksQueued);
    }

    [Fact]
    public async Task Sweep_PlaylistTrackBesideALikedOne_CountsAsOwned()
    {
        await using var db = NewContext();
        AddCanonicalAlbum(db, Artist, Album, "One", "Two", "Three");
        var fromPlaylist = Song("/downloads/two.mp3", Artist, Album, title: "Two", track: 2);
        db.Songs.Add(Song("/src/one.mp3", Artist, Album, title: "One", track: 1));
        db.Songs.Add(fromPlaylist);
        await db.SaveChangesAsync();
        LinkToSource(db, fromPlaylist, WishlistSourceType.Playlist);
        await db.SaveChangesAsync();

        var result = await CreateSweep(db).SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.TracksQueued);
        var queued = await db.WishlistItems.IgnoreQueryFilters()
            .Where(w => w.Origin == WishlistItemOrigin.AlbumCompletion)
            .SingleAsync();
        Assert.Equal("Three", queued.Title);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    internal static void LinkToSource(
        MusicHoarderDbContext db,
        SongMetadata song,
        WishlistSourceType sourceType,
        WishlistItemStatus status = WishlistItemStatus.Downloaded)
    {
        var source = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = sourceType,
            Name = "RapCaviar",
        };
        db.WishlistSources.Add(source);
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = source,
            Title = song.Title ?? string.Empty,
            Artist = song.Artist ?? string.Empty,
            Status = status,
            DownloadedSongId = song.Id,
        });
    }

    private static async Task AssertSkipped(MusicHoarderDbContext db, string reason)
    {
        var marker = await db.AlbumCompletionStates.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(AlbumCompletionStatus.Skipped, marker.Status);
        Assert.Equal(reason, marker.SkipReason);
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().ToListAsync());
    }

    internal static CanonicalAlbum AddCanonicalAlbum(
        MusicHoarderDbContext db, string artist, string album, params string[] trackTitles)
        => AddCanonicalAlbumAs(db, artist, album, displayArtist: null, trackTitles);

    /// <summary>Same, but with a reconciled display artist that differs from the local tags.</summary>
    private static CanonicalAlbum AddCanonicalAlbumAs(
        MusicHoarderDbContext db, string artist, string album, string? displayArtist, params string[] trackTitles)
    {
        var row = new CanonicalAlbum
        {
            ArtistKey = Api.Matching.TitleNormalizer.NormalizeForSearch(artist),
            AlbumKey = Api.Matching.TitleNormalizer.NormalizeForSearch(album),
            DisplayArtist = displayArtist ?? artist,
            DisplayTitle = album,
            Status = CanonicalAlbumStatus.Fetched,
            FetchedAtUtc = DateTime.UtcNow,
            ResolvedTrackCount = trackTitles.Length,
        };
        for (var i = 0; i < trackTitles.Length; i++)
            row.Tracks.Add(new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = i + 1, Title = trackTitles[i] });

        db.CanonicalAlbums.Add(row);
        return row;
    }

    internal static SongMetadata Song(
        string sourcePath, string? albumArtist, string album, string title, int track, string? artist = null) => new()
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = Path.GetExtension(sourcePath),
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = EnrichmentStatus.Matched,
            AlbumArtist = albumArtist,
            Artist = artist ?? albumArtist,
            Album = album,
            Title = title,
            DiscNumber = 1,
            TrackNumber = track,
        };

    internal static AlbumCompletionSweep CreateSweep(
        MusicHoarderDbContext db,
        bool runtimeEnabled = true,
        Action<MusicEnricherOptions>? configure = null,
        IAlbumCompletionIdentityResolver? identityResolver = null)
    {
        var opts = new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            DownloadDirectory = "/downloads",
            EnableWishlistDownloads = true,
            EnableAlbumCompletion = true,
        };
        configure?.Invoke(opts);

        return new AlbumCompletionSweep(
            db,
            new TestOwnerLookupService(),
            new StubRuntimeSettings(runtimeEnabled && opts.EnableAlbumCompletion),
            identityResolver ?? new StubIdentityResolver(),
            Microsoft.Extensions.Options.Options.Create(opts),
            Microsoft.Extensions.Options.Options.Create(new SyncOptions()),
            NullLogger<AlbumCompletionSweep>.Instance);
    }

    internal static MusicHoarderDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    /// <summary>Identifies canonical tracks by title, standing in for the Spotify album lookup.</summary>
    private sealed class StubIdentityResolver(params (string Title, string SpotifyId)[] ids)
        : IAlbumCompletionIdentityResolver
    {
        public Task<IReadOnlyDictionary<int, string>> ResolveSpotifyTrackIdsAsync(
            CanonicalAlbum album, IReadOnlyList<CanonicalAlbumTrack> tracks, CancellationToken ct)
        {
            var byTitle = ids.ToDictionary(x => x.Title, x => x.SpotifyId, StringComparer.Ordinal);
            var resolved = tracks
                .Where(t => t.Title is not null && byTitle.ContainsKey(t.Title))
                .ToDictionary(t => t.Id, t => byTitle[t.Title!]);
            return Task.FromResult<IReadOnlyDictionary<int, string>>(resolved);
        }
    }

    private sealed class StubRuntimeSettings(bool albumCompletionEnabled) : IRuntimeSettingsService
    {
        private readonly EffectiveSettings _effective = new(
            EnableAcoustIdProvider: true,
            EnableMusicBrainzWebProvider: true,
            EnableSpotifyApiProvider: true,
            EnableTrackerProvider: true,
            EnableDeezerProvider: true,
            EnableAppleMusicProvider: true,
            QualityGradingEnabled: true,
            AutoDownloadWishlist: true,
            AlbumCompletionEnabled: albumCompletionEnabled,
            ReleaseStagedSourcesEnabled: false,
            UpdatedAtUtc: null);

        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(_effective);

        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) =>
            Task.FromResult(_effective);
    }
}
