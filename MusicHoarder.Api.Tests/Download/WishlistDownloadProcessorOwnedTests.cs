using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// A requested track the owner already has is skipped even when the Spotify match cache has no row for
/// it yet. A like arrives under a Spotify id the cache has never seen, and the match sweep runs every two
/// hours, so the downloader cannot wait for it.
/// </summary>
public partial class WishlistDownloadProcessorTests
{
    [Fact]
    [Trait("Regression", "2026-12-07 re-downloads of owned likes")]
    public async Task ProcessBatch_LikedTrackOwnedUnderAnotherSpotifyId_IsSkippedWithoutAMatchCacheRow()
    {
        // Item 14818 in prod: liked under a second Spotify id, no cache row, and downloaded a second time.
        await using var db = CreateDbContext();
        var song = AddLibrarySong(db, "Travis Scott", "Antidote", spotifyId: "1wHZx0LgzFHyeIZkUydNXq", isrc: "USSM11506105");
        song.AcquisitionIntent = SongAcquisitionIntent.AlbumFill;
        var fill = MakeLinkable(song.SourcePath, WishlistItemOrigin.AlbumCompletion);
        fill.DownloadedSongId = song.Id;
        db.WishlistItems.Add(fill);
        var liked = Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", "USSM11506105");
        db.WishlistItems.Add(liked);
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        var (processed, downloaded) = await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Equal((1, 0), (processed, downloaded));
        Assert.Empty(requests);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == liked.Id);
        Assert.Equal(WishlistItemStatus.SkippedOwned, item.Status);
        Assert.Equal(song.Id, item.DownloadedSongId);
        var stamped = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == song.Id);
        Assert.Equal(SongAcquisitionIntent.Explicit, stamped.AcquisitionIntent);
    }

    [Fact]
    public async Task ProcessBatch_RequestedTrackNotInTheLibrary_StillDownloads()
    {
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Travis Scott", "Antidote", spotifyId: "1wHZx0LgzFHyeIZkUydNXq", isrc: "USSM11506105");
        db.WishlistItems.Add(Requested("6gBFPUFcJLzWGx4lenP6h2", "Travis Scott", "goosebumps", "USSM11608563"));
        await db.SaveChangesAsync();

        var provider = new FakeDownloadProvider(_ => DownloadResult.Ok("/src/wishlist/x.opus"));
        var (_, downloaded) = await CreateProcessor(provider).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(1, downloaded);
        Assert.Equal(1, provider.Calls);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessBatch_OwnedIsrcAndTitle_SkipsDespiteADifferentArtistCredit(bool downloadedBefore)
    {
        // Spotify credits "The Game, Lil Wayne"; the library song says "The Game".
        await using var db = CreateDbContext();
        var song = AddLibrarySong(db, "The Game", "My Life (feat. Lil Wayne)", isrc: "USUM70827154");
        var requested = Requested("4wUPzQ0cusl9je1YyA1gBu", "The Game, Lil Wayne", "My Life", "USUM70827154");
        // Its own download still counts as picked by hand; one that is gone says nothing about the song found here.
        requested.DownloadedFromPickedProvider = true;
        requested.DownloadedFilePath = downloadedBefore ? song.SourcePath : null;
        db.WishlistItems.Add(requested);
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Empty(requests);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((WishlistItemStatus.SkippedOwned, song.Id), (item.Status, item.DownloadedSongId));
        Assert.Equal(downloadedBefore, item.DownloadedFromPickedProvider);
    }

    [Fact]
    public async Task ProcessBatch_DeezerItemWithoutASpotifyId_IsSkippedByIsrc()
    {
        await using var db = CreateDbContext();
        var song = AddLibrarySong(db, "Danny Vera", "Roller Coaster", isrc: "NLB601800405");
        var item = Requested(spotifyTrackId: null, "Danny Vera", "Roller Coaster", "nlb-601800405");
        item.DeezerTrackId = "571234562";
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Empty(requests);
        var stored = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((WishlistItemStatus.SkippedOwned, song.Id), (stored.Status, stored.DownloadedSongId));
    }

    [Fact]
    public async Task ProcessBatch_IsrcOnASongWithAnotherTitle_StillDownloads()
    {
        // An ISRC enrichment put on the wrong song is not proof the owner has this one.
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Ski Mask The Slump God", "Faucet Failure", isrc: "USUM72220348");
        db.WishlistItems.Add(Requested("40RLAPZqX4cwNXEQZkPwWZ", "Ski Mask The Slump God", "OOGA BOOGA!", "USUM72220348"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Fact]
    public async Task ProcessBatch_IsrcOnlyMatchesACensoredCopy_StillDownloads()
    {
        // The owner has the recording only as a file with words muted, so the request is still wanted.
        await using var db = CreateDbContext();
        var censored = AddLibrarySong(db, "The Game", "My Life", isrc: "USUM70827154");
        AddCleanEditCheck(db, censored, CleanEditVerdict.MutedWords);
        db.WishlistItems.Add(Requested("4wUPzQ0cusl9je1YyA1gBu", "The Game, Lil Wayne", "My Life", "USUM70827154"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Fact]
    public async Task ProcessBatch_FuzzyTitleMatch_StillDownloads()
    {
        // The sweep calls this a PossibleMatch, and a possible match never stops a download.
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Travis Scott", "Antidote (Live)");
        db.WishlistItems.Add(Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote Live", isrc: null));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Fact]
    public async Task ProcessBatch_OnlyALiveTakeOfTheTitle_StillDownloadsTheStudioRecording()
    {
        // The normalizer drops "(Live)", so the name alone would call the live take the studio song.
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Travis Scott", "Antidote (Live)", spotifyId: "4LIVEtakeAntidoteXXXXX", isrc: "USSM11999999");
        db.WishlistItems.Add(Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", "USSM11506105"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Fact]
    public async Task ProcessBatch_TitleMatchesOnlyACensoredCopy_StillDownloads()
    {
        await using var db = CreateDbContext();
        var censored = AddLibrarySong(db, "Travis Scott", "Antidote", spotifyId: "1wHZx0LgzFHyeIZkUydNXq");
        AddCleanEditCheck(db, censored, CleanEditVerdict.MutedWords);
        db.WishlistItems.Add(Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", "USSM11506105"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Fact]
    public async Task ProcessBatch_TitleMatchesACensoredAndAnUncensoredCopy_SkipsToTheUncensoredOne()
    {
        await using var db = CreateDbContext();
        var censored = AddLibrarySong(db, "Travis Scott", "Antidote");
        AddCleanEditCheck(db, censored, CleanEditVerdict.CleanMaster);
        var explicitCopy = AddLibrarySong(db, "Travis Scott", "Antidote");
        db.WishlistItems.Add(Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", isrc: null));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Empty(requests);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(explicitCopy.Id, item.DownloadedSongId);
    }

    [Fact]
    public async Task ProcessBatch_StoredIsrcWithSpacesAndDashes_StillMatches()
    {
        await using var db = CreateDbContext();
        var song = AddLibrarySong(db, "The Game", "My Life", isrc: " usum7-0827154 ");
        db.WishlistItems.Add(Requested("4wUPzQ0cusl9je1YyA1gBu", "The Game, Lil Wayne", "My Life", "USUM70827154"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Empty(requests);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(song.Id, item.DownloadedSongId);
    }

    [Theory]
    [InlineData("Dreams - 2004 Remaster", "Dreams (2004 Remaster)")]
    [InlineData("Home - 2019 Remaster", "Home")]
    public async Task ProcessBatch_SameIsrcWithASpotifyDashSuffix_IsSkipped(string requested, string owned)
    {
        await using var db = CreateDbContext();
        var song = AddLibrarySong(db, "Fleetwood Mac", owned, isrc: "USRE10400001");
        db.WishlistItems.Add(Requested("5new0SpotifyIdForDreams", "Fleetwood Mac, Someone", requested, "USRE10400001"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Empty(requests);
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(song.Id, item.DownloadedSongId);
    }

    [Fact]
    public async Task ProcessBatch_SameIsrcButAnInstrumentalSuffix_StillDownloads()
    {
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Outkast", "Jazzy Belle", isrc: "USLF29600123");
        db.WishlistItems.Add(Requested("6new0SpotifyIdJazzyBelle", "Outkast, Someone", "Jazzy Belle - Instrumental", "USLF29600123"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Theory]
    [InlineData("Travis Scott", "USSM11506105")]
    [InlineData("Travis Scott, Someone Else", "USSM11506105")]
    public async Task ProcessBatch_OwnedTwiceWithAHiddenDuplicate_LinksTheKeeper(string requestedArtist, string isrc)
    {
        // By name (first case) or by ISRC (second), the link goes to the copy duplicate detection kept, which
        // is then promoted out of album fill.
        await using var db = CreateDbContext();
        var hidden = AddLibrarySong(db, "Travis Scott", "Antidote", isrc: isrc);
        hidden.IsDuplicate = true;
        var keeper = AddLibrarySong(db, "Travis Scott", "Antidote", isrc: isrc);
        keeper.AcquisitionIntent = SongAcquisitionIntent.AlbumFill;
        var fill = MakeLinkable(keeper.SourcePath, WishlistItemOrigin.AlbumCompletion);
        fill.DownloadedSongId = keeper.Id;
        db.WishlistItems.Add(fill);
        var liked = Requested("3iqRfEJtelj2MXJe4TuTEB", requestedArtist, "Antidote", isrc);
        db.WishlistItems.Add(liked);
        await db.SaveChangesAsync();

        await CreateProcessor(Recording([])).ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == liked.Id);
        Assert.Equal((WishlistItemStatus.SkippedOwned, keeper.Id), (item.Status, item.DownloadedSongId));
        var stamped = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == keeper.Id);
        Assert.Equal(SongAcquisitionIntent.Explicit, stamped.AcquisitionIntent);
    }

    [Theory]
    [InlineData("Antidote (Alice Remix)", "Antidote (Bob Remix)", false)]
    [InlineData("Antidote [Bob Remix]", "Antidote (Bob Remix)", true)]
    public async Task ProcessBatch_NamedRemix_IsOwnedOnlyAsThatRemix(string requested, string owned, bool skipped)
    {
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Travis Scott", owned);
        db.WishlistItems.Add(Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", requested, isrc: null));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(skipped ? 0 : 1, requests.Count);
    }

    [Fact]
    public async Task ProcessBatch_SameIsrcOnAnotherPart_StillDownloads()
    {
        // A shared ISRC is a tagging mistake here; the part names say the recordings differ.
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Edward Sharpe & The Magnetic Zeros", "Home - Part One", isrc: "USRC10900001");
        db.WishlistItems.Add(Requested("7new0SpotifyIdHomePartTwo", "Edward Sharpe, Someone", "Home - Part Two", "USRC10900001"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Fact]
    public async Task ProcessBatch_SpotifyIdOnlyOnAHiddenDuplicate_LinksItsKeeper()
    {
        // Only the hidden copy carries the liked Spotify id; the keeper is the song the owner sees.
        await using var db = CreateDbContext();
        var keeper = AddLibrarySong(db, "Travis Scott", "Antidote (Rodeo)");
        keeper.AcquisitionIntent = SongAcquisitionIntent.AlbumFill;
        var hidden = AddLibrarySong(db, "Travis Scott", "Antidote", spotifyId: "3iqRfEJtelj2MXJe4TuTEB");
        hidden.IsDuplicate = true;
        hidden.DuplicateOfId = keeper.Id;
        var fill = MakeLinkable(keeper.SourcePath, WishlistItemOrigin.AlbumCompletion);
        fill.DownloadedSongId = keeper.Id;
        db.WishlistItems.Add(fill);
        var liked = Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", isrc: null);
        db.WishlistItems.Add(liked);
        await db.SaveChangesAsync();

        await CreateProcessor(Recording([])).ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == liked.Id);
        Assert.Equal((WishlistItemStatus.SkippedOwned, keeper.Id), (item.Status, item.DownloadedSongId));
        var stamped = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == keeper.Id);
        Assert.Equal(SongAcquisitionIntent.Explicit, stamped.AcquisitionIntent);
    }

    [Theory]
    [InlineData("3iqRfEJtelj2MXJe4TuTEB", null)]
    [InlineData(null, "USSM11506105")]
    public async Task ProcessBatch_OnlyAnUncensoredHiddenCopyUnderACensoredKeeper_StillDownloads(
        string? hiddenSpotifyId, string? isrc)
    {
        // The song the owner sees is the clean master; the explicit file is hidden as its duplicate. Linking
        // the keeper would claim the explicit track is in the library, so the request downloads, as it did
        // before the owned check.
        await using var db = CreateDbContext();
        var keeper = AddLibrarySong(db, "Travis Scott", "Antidote (Rodeo)", isrc: isrc);
        AddCleanEditCheck(db, keeper, CleanEditVerdict.CleanMaster);
        var hidden = AddLibrarySong(db, "Travis Scott", "Antidote", spotifyId: hiddenSpotifyId, isrc: isrc);
        hidden.IsDuplicate = true;
        hidden.DuplicateOfId = keeper.Id;
        db.WishlistItems.Add(Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott, Someone Else", "Antidote", isrc));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [Fact]
    public async Task ProcessBatch_SpotifyIdOnAHiddenCopyUnderACensoredKeeper_StillTriesTheIsrcRule()
    {
        // The copy carrying the liked Spotify id is no match, but a visible song with the same ISRC and title is.
        await using var db = CreateDbContext();
        var censoredKeeper = AddLibrarySong(db, "Travis Scott", "Antidote (Clean)");
        AddCleanEditCheck(db, censoredKeeper, CleanEditVerdict.CleanMaster);
        var hidden = AddLibrarySong(db, "Travis Scott", "Antidote", spotifyId: "3iqRfEJtelj2MXJe4TuTEB");
        hidden.IsDuplicate = true;
        hidden.DuplicateOfId = censoredKeeper.Id;
        var visible = AddLibrarySong(db, "Travis Scott", "Antidote", isrc: "USSM11506105");
        var liked = Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott, Someone Else", "Antidote", "USSM11506105");
        db.WishlistItems.Add(liked);
        await db.SaveChangesAsync();

        await CreateProcessor(Recording([])).ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == liked.Id);
        Assert.Equal((WishlistItemStatus.SkippedOwned, visible.Id), (item.Status, item.DownloadedSongId));
    }

    [Theory]
    [InlineData("Travis Scott")]
    [InlineData("Travis Scott, Someone Else")]
    public async Task ProcessBatch_FirstHiddenCopyUnderACensoredKeeper_TheNextCopyStillLinksItsKeeper(string requestedArtist)
    {
        // By name (first case) or by ISRC (second): the lowest-id copy hides under a censored keeper, the next
        // under an uncensored one, which is the song to link.
        await using var db = CreateDbContext();
        var censoredKeeper = AddLibrarySong(db, "Travis Scott", "Antidote (Clean)");
        AddCleanEditCheck(db, censoredKeeper, CleanEditVerdict.MutedWords);
        // Named so that it is no name match itself: only the second copy leads to it.
        var keeper = AddLibrarySong(db, "Travis Scott", "Antidote - Rodeo Version");
        var first = AddLibrarySong(db, "Travis Scott", "Antidote", isrc: "USSM11506105");
        first.IsDuplicate = true;
        first.DuplicateOfId = censoredKeeper.Id;
        var second = AddLibrarySong(db, "Travis Scott", "Antidote", isrc: "USSM11506105");
        second.IsDuplicate = true;
        second.DuplicateOfId = keeper.Id;
        var liked = Requested("3iqRfEJtelj2MXJe4TuTEB", requestedArtist, "Antidote", "USSM11506105");
        db.WishlistItems.Add(liked);
        await db.SaveChangesAsync();

        await CreateProcessor(Recording([])).ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == liked.Id);
        Assert.Equal((WishlistItemStatus.SkippedOwned, keeper.Id), (item.Status, item.DownloadedSongId));
    }

    [Fact]
    public async Task ProcessBatch_CachedMatchOnAHiddenCopyUnderACensoredKeeper_LinksTheCopyItself()
    {
        // The match cache already calls it owned; a censored keeper is no better a link than the copy it hides.
        await using var db = CreateDbContext();
        var keeper = AddLibrarySong(db, "Travis Scott", "Antidote");
        AddCleanEditCheck(db, keeper, CleanEditVerdict.MutedWords);
        var hidden = AddLibrarySong(db, "Travis Scott", "Antidote");
        hidden.IsDuplicate = true;
        hidden.DuplicateOfId = keeper.Id;
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "3iqRfEJtelj2MXJe4TuTEB",
            MatchStatus = (int)ComparisonMatchStatus.InLibrary,
            MatchedSongId = hidden.Id,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        var liked = Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", isrc: null);
        db.WishlistItems.Add(liked);
        await db.SaveChangesAsync();

        await CreateProcessor(Recording([])).ProcessBatchAsync(db, Owner, default);

        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Id == liked.Id);
        Assert.Equal((WishlistItemStatus.SkippedOwned, hidden.Id), (item.Status, item.DownloadedSongId));
    }

    [Theory]
    [InlineData("Home (Part Two)", "Home (Part One)", false)]
    [InlineData("Home (Part Two)", "Home (Pt. 2)", true)]
    [InlineData("Home (Part XII)", "Home (Part XI)", false)]
    [InlineData("Home (Part2)", "Home (Part1)", false)]
    public async Task ProcessBatch_PartNumberInBrackets_IsOwnedOnlyAsThatPart(string requested, string owned, bool skipped)
    {
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Edward Sharpe & The Magnetic Zeros", owned);
        db.WishlistItems.Add(Requested("7new0SpotifyIdHomePartTwo", "Edward Sharpe & The Magnetic Zeros", requested, isrc: null));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(skipped ? 0 : 1, requests.Count);
    }

    [Theory]
    [InlineData("Song (Live at Wembley, 2004 Remaster)", "Song (Live at Wembley)")]
    [InlineData("Song - Live (2004 Remaster)", "Song (Live) - 2004 Remaster")]
    [InlineData("Song (feat. Guest - Live)", "Song - Live")]
    public async Task ProcessBatch_SameIsrcAndVersionUnderAnEditionLabel_IsSkipped(string requested, string owned)
    {
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Artist", owned, isrc: "GBAAA0400001");
        db.WishlistItems.Add(Requested("4new0SpotifyIdLiveTake", "Artist, Guest", requested, "GBAAA0400001"));
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Empty(requests);
    }

    [Theory]
    [InlineData(WishlistItemOrigin.AlbumCompletion, null)]
    [InlineData(WishlistItemOrigin.ArtistRequest, null)]
    [InlineData(WishlistItemOrigin.UserRequested, "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    public async Task ProcessBatch_AlbumFillOrPinnedSource_DownloadsATitleTheLibraryHas(
        WishlistItemOrigin origin, string? sourceUrl)
    {
        // An album copy of a song the owner has as a single, or one exact video, is what was asked for.
        await using var db = CreateDbContext();
        AddLibrarySong(db, "Travis Scott", "Antidote", isrc: "USSM11506105");
        var item = Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", "USSM11506105");
        item.Origin = origin;
        item.SourceUrl = sourceUrl;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        Assert.Single(requests);
    }

    [PostgresFact]
    public async Task ProcessBatch_OwnedCheck_RunsAsSqlOnPostgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var byTitle = AddLibrarySong(db, "Travis Scott", "Antidote", spotifyId: "1wHZx0LgzFHyeIZkUydNXq", isrc: "USSM11506105");
        var byIsrc = AddLibrarySong(db, "The Game", "My Life", isrc: " usum7-0827154 ");
        var censored = AddLibrarySong(db, "Drake", "Rich Flex", isrc: "USUG12208614");
        AddCleanEditCheck(db, censored, CleanEditVerdict.CleanMaster);
        // A found and a cached match on hidden copies, each linked to its keeper.
        var sickoKeeper = AddLibrarySong(db, "Travis Scott", "SICKO MODE (Astroworld)");
        var sickoCopy = AddLibrarySong(db, "Travis Scott", "SICKO MODE", spotifyId: "2xLMifQCjDGFmkHkpNLD9h");
        var goosebumpsKeeper = AddLibrarySong(db, "Travis Scott", "goosebumps");
        var goosebumpsCopy = AddLibrarySong(db, "Travis Scott", "goosebumps");
        (sickoCopy.IsDuplicate, sickoCopy.DuplicateOfId) = (true, sickoKeeper.Id);
        (goosebumpsCopy.IsDuplicate, goosebumpsCopy.DuplicateOfId) = (true, goosebumpsKeeper.Id);
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "6gBFPUFcJLzWGx4lenP6h2",
            MatchStatus = (int)ComparisonMatchStatus.InLibrary,
            MatchedSongId = goosebumpsCopy.Id,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        var antidote = Requested("3iqRfEJtelj2MXJe4TuTEB", "Travis Scott", "Antidote", "USSM11506105");
        var myLife = Requested("4wUPzQ0cusl9je1YyA1gBu", "The Game, Lil Wayne", "My Life", "USUM70827154");
        var richFlex = Requested("7uWIJXsugQIMaxcYXMxeZV", "Drake, 21 Savage", "Rich Flex", "USUG12208614");
        var sicko = Requested("2xLMifQCjDGFmkHkpNLD9h", "Travis Scott, Drake", "SICKO MODE", isrc: null);
        var goosebumps = Requested("6gBFPUFcJLzWGx4lenP6h2", "Travis Scott", "goosebumps", isrc: null);
        db.WishlistItems.AddRange(antidote, myLife, richFlex, sicko, goosebumps);
        await db.SaveChangesAsync();

        var requests = new ConcurrentBag<DownloadRequest>();
        await CreateProcessor(Recording(requests)).ProcessBatchAsync(db, Owner, default);

        var items = await db.WishlistItems.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(w => w.Id);
        Assert.Equal((WishlistItemStatus.SkippedOwned, byTitle.Id), (items[antidote.Id].Status, items[antidote.Id].DownloadedSongId));
        Assert.Equal((WishlistItemStatus.SkippedOwned, byIsrc.Id), (items[myLife.Id].Status, items[myLife.Id].DownloadedSongId));
        Assert.Equal(WishlistItemStatus.NotFound, items[richFlex.Id].Status);
        Assert.Equal((WishlistItemStatus.SkippedOwned, sickoKeeper.Id), (items[sicko.Id].Status, items[sicko.Id].DownloadedSongId));
        Assert.Equal(
            (WishlistItemStatus.SkippedOwned, goosebumpsKeeper.Id),
            (items[goosebumps.Id].Status, items[goosebumps.Id].DownloadedSongId));
        Assert.Equal(["7uWIJXsugQIMaxcYXMxeZV"], requests.Select(r => r.SpotifyTrackId));
    }

    private static FakeDownloadProvider Recording(ConcurrentBag<DownloadRequest> requests) =>
        new(req =>
        {
            requests.Add(req);
            return DownloadResult.Missing();
        });

    private static SongMetadata AddLibrarySong(
        MusicHoarderDbContext db, string artist, string title, string? spotifyId = null, string? isrc = null)
    {
        var song = AddSong(db, $"/src/library/{Guid.NewGuid():N}.flac");
        song.Artist = artist;
        song.Title = title;
        song.SpotifyId = spotifyId;
        song.Isrc = isrc;
        db.SaveChanges();
        return song;
    }

    private static void AddCleanEditCheck(MusicHoarderDbContext db, SongMetadata song, CleanEditVerdict verdict)
    {
        db.CleanEditChecks.Add(new CleanEditCheck
        {
            SongId = song.Id,
            OwnerUserId = song.OwnerUserId,
            Verdict = verdict,
            FileStamp = song.SourcePath,
            CheckedAtUtc = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private static WishlistItem Requested(string? spotifyTrackId, string artist, string title, string? isrc)
    {
        var item = MakePending(spotifyTrackId!);
        item.SpotifyTrackId = spotifyTrackId;
        item.Artist = artist;
        item.Title = title;
        item.Isrc = isrc;
        return item;
    }
}
