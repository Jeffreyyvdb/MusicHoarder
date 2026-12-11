using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// "Why is this in my library": the reason each track gets, and the chain from an album fill back to
/// the owned track that started it — the one link nothing stores.
/// </summary>
public class SongProvenanceTests
{
    private const string DownloadDir = "/data/downloads";
    private const string SyncedDir = "/data/synced";
    private const double AlbumTitleThreshold = 85; // MusicEnricherOptions.IdentityTitleThreshold's default

    [Theory]
    [InlineData(SongOriginKind.Scanned, SongOriginSource.None, ProvenanceReason.LocalFile)]
    // Liked on Spotify but already on disk: the like found the file, it did not bring it.
    [InlineData(SongOriginKind.Scanned, SongOriginSource.SpotifyLiked, ProvenanceReason.LocalFile)]
    [InlineData(SongOriginKind.Synced, SongOriginSource.None, ProvenanceReason.Synced)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.SpotifyLiked, ProvenanceReason.SpotifyLiked)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.SpotifyPlaylist, ProvenanceReason.SpotifyPlaylist)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.DeezerPlaylist, ProvenanceReason.DeezerPlaylist)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.YouTubePlaylist, ProvenanceReason.YouTubePlaylist)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.DirectUrl, ProvenanceReason.Link)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.AlbumCompletion, ProvenanceReason.AlbumFill)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.None, ProvenanceReason.Downloaded)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.ArtistRequest, ProvenanceReason.ArtistRequest)]
    [InlineData(SongOriginKind.Downloaded, SongOriginSource.FollowedArtist, ProvenanceReason.FollowedArtist)]
    public void ReasonFor_ExplicitSongs(SongOriginKind kind, SongOriginSource source, ProvenanceReason expected)
    {
        var reason = SongProvenanceService.ReasonFor(
            SongAcquisitionIntent.Explicit, new SongOrigin(kind, source, null, null));

        Assert.Equal(expected, reason);
    }

    [Theory]
    [InlineData(WishlistItemOrigin.ArtistRequest, SongOriginSource.ArtistRequest, "You asked for “Discovery”")]
    [InlineData(WishlistItemOrigin.ArtistMonitor, SongOriginSource.FollowedArtist, "New release “Discovery”")]
    public void ArtistReleases_AreExplainedByTheReleaseTheyCameWith(
        WishlistItemOrigin origin, SongOriginSource expectedSource, string expectedLabel)
    {
        var link = new WishlistLink(null, null, null, null, origin, "Discovery");
        var resolved = SongOriginResolver.Resolve($"{DownloadDir}/x.flac", link, DownloadDir, SyncedDir);
        Assert.Equal(expectedSource, resolved.Source);
        Assert.Equal("Discovery", resolved.Detail);

        var reason = SongProvenanceService.ReasonFor(SongAcquisitionIntent.Explicit, resolved);
        Assert.Equal(expectedLabel, SongProvenanceService.Describe(reason, resolved.Detail).Label);
    }

    [Fact]
    public void ReasonFor_AlbumFillIntentWinsEvenWhenTheWishlistLinkIsGone()
    {
        var reason = SongProvenanceService.ReasonFor(
            SongAcquisitionIntent.AlbumFill,
            new SongOrigin(SongOriginKind.Downloaded, SongOriginSource.None, null, null));

        Assert.Equal(ProvenanceReason.AlbumFill, reason);
    }

    [Fact]
    public async Task Build_GroupsByCollectionAndNamesThePlaylist()
    {
        var addedToPlaylist = new DateTime(2025, 3, 3, 0, 0, 0, DateTimeKind.Utc);
        await using var db = NewContext();
        var local = Song("/music/Daft Punk/Discovery/01 One More Time.flac", "One More Time");
        var fromPlaylist = Song($"{DownloadDir}/02 Aerodynamic.opus", "Aerodynamic");
        db.Songs.AddRange(local, fromPlaylist);
        await db.SaveChangesAsync();
        AddPlaylistItem(db, fromPlaylist.Id, "Late Night", addedToPlaylist);
        await db.SaveChangesAsync();

        var result = await Build(db, local.Id, fromPlaylist.Id);

        Assert.Equal(2, result.Groups.Count);
        var playlist = result.Groups.Single(g => g.Reason == nameof(ProvenanceReason.SpotifyPlaylist));
        Assert.Equal("From Spotify playlist “Late Night”", playlist.Label);
        var track = Assert.Single(playlist.Tracks);
        Assert.Equal(addedToPlaylist, track.AtUtc);
        Assert.Equal("Added to the playlist", track.AtLabel);

        var folder = result.Groups.Single(g => g.Reason == nameof(ProvenanceReason.LocalFile));
        Assert.Equal("Found", Assert.Single(folder.Tracks).AtLabel);
        Assert.Equal("From your music folder + 1 more", result.Summary);
    }

    [Fact]
    public async Task Build_AlbumFill_NamesTheOwnedTrackItStartedFrom()
    {
        await using var db = NewContext();
        var seed = Song($"{DownloadDir}/01 One More Time.opus", "One More Time");
        var filledA = Song($"{DownloadDir}/02 Aerodynamic.opus", "Aerodynamic", SongAcquisitionIntent.AlbumFill);
        var filledB = Song($"{DownloadDir}/03 Digital Love.opus", "Digital Love", SongAcquisitionIntent.AlbumFill);
        db.Songs.AddRange(seed, filledA, filledB);
        await db.SaveChangesAsync();

        AddPlaylistItem(db, seed.Id, "Late Night", DateTime.UtcNow);
        var album = AddCanonicalAlbum(db);
        await db.SaveChangesAsync();
        var queuedAt = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        AddFillItem(db, filledA, album.Id, queuedAt);
        AddFillItem(db, filledB, album.Id, queuedAt.AddMinutes(1));
        await db.SaveChangesAsync();

        var result = await Build(db, seed.Id, filledA.Id, filledB.Id);

        Assert.Equal("From Spotify playlist “Late Night” · 2 filled in", result.Summary);
        Assert.Equal(nameof(ProvenanceReason.SpotifyPlaylist), result.PrimaryReason);

        var fill = result.Groups.Single(g => g.Reason == nameof(ProvenanceReason.AlbumFill));
        Assert.Equal(2, fill.Tracks.Count);
        Assert.NotNull(fill.Fill);
        Assert.Equal("Discovery", fill.Fill!.Album);
        Assert.Equal(queuedAt, fill.Fill.QueuedAtUtc);
        var started = Assert.Single(fill.Fill.Seeds);
        Assert.Equal(seed.Id, started.SongId);
        Assert.Equal("From Spotify playlist “Late Night”", started.Label);
        Assert.Contains("You had “One More Time” from “Discovery”", fill.Explanation);
    }

    [Fact]
    public async Task Build_AlbumFill_FindsTheSeedWhenOnlyTheFilledTracksWereAskedAbout()
    {
        // The fill tracks can land under a different album name than the one completion was filling in
        // (enrichment matched them to another release), so the page listing them may not hold the seed.
        await using var db = NewContext();
        var seed = Song("/music/Daft Punk/Discovery/01 One More Time.flac", "One More Time");
        var filled = Song($"{DownloadDir}/02 Aerodynamic.opus", "Aerodynamic", SongAcquisitionIntent.AlbumFill);
        filled.Album = "Discovery (Deluxe)";
        db.Songs.AddRange(seed, filled);
        await db.SaveChangesAsync();
        var album = AddCanonicalAlbum(db);
        await db.SaveChangesAsync();
        AddFillItem(db, filled, album.Id, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var result = await Build(db, filled.Id);

        Assert.Equal("Filled in by album completion", result.Summary);
        var fill = Assert.Single(result.Groups);
        var started = Assert.Single(fill.Fill!.Seeds);
        Assert.Equal(seed.Id, started.SongId);
        Assert.Equal("From your music folder", started.Label);
    }

    [Fact]
    public async Task Build_AlbumFill_KeepsADeletedSeedButPrefersALiveOne()
    {
        await using var db = NewContext();
        var gone = Song("/music/Daft Punk/Discovery/01 One More Time.flac", "One More Time");
        gone.AcquiredAtUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        gone.SoftDelete();
        var live = Song("/music/Daft Punk/Discovery/04 Harder Better.flac", "Harder, Better, Faster, Stronger");
        live.AcquiredAtUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var filled = Song($"{DownloadDir}/02 Aerodynamic.opus", "Aerodynamic", SongAcquisitionIntent.AlbumFill);
        db.Songs.AddRange(gone, live, filled);
        await db.SaveChangesAsync();
        var album = AddCanonicalAlbum(db);
        await db.SaveChangesAsync();
        AddFillItem(db, filled, album.Id, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var result = await Build(db, filled.Id);

        var seeds = Assert.Single(result.Groups).Fill!.Seeds;
        Assert.Equal([live.Id, gone.Id], seeds.Select(s => s.SongId));
        Assert.False(seeds[0].IsDeleted);
        Assert.True(seeds[1].IsDeleted);
    }

    [Fact]
    public async Task Build_AlbumFill_SaysSoWhenTheSeedCannotBeFound()
    {
        await using var db = NewContext();
        var filled = Song($"{DownloadDir}/02 Aerodynamic.opus", "Aerodynamic", SongAcquisitionIntent.AlbumFill);
        // Another fill track under the same key is not a seed: nobody asked for it either.
        var alsoFilled = Song($"{DownloadDir}/03 Digital Love.opus", "Digital Love", SongAcquisitionIntent.AlbumFill);
        db.Songs.AddRange(filled, alsoFilled);
        await db.SaveChangesAsync();
        var album = AddCanonicalAlbum(db);
        await db.SaveChangesAsync();
        AddFillItem(db, filled, album.Id, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var result = await Build(db, filled.Id);

        var fill = Assert.Single(result.Groups);
        Assert.Empty(fill.Fill!.Seeds);
        Assert.Contains("no longer in your library", fill.Explanation);
    }

    [Fact]
    public async Task Build_AlbumFillOfAMistakenAlbum_SaysWhatItWasMistakenFor()
    {
        // Album completion took Kanye's unreleased "CHIRAQ" for a cumbia record. The row is keyed under the
        // name the heal had given the CHIRAQ songs; the heal has since given them back their own, so the
        // album title alone finds what started it.
        await using var db = NewContext();
        var seed = Song("/data/synced/Kanye West/03 Awesome.mp3", "Awesome");
        seed.Artist = seed.AlbumArtist = "Kanye West";
        seed.Album = "CHIRAQ";
        var filled = Song($"{DownloadDir}/ni-juana.opus", "Ni Juana la Cubana", SongAcquisitionIntent.AlbumFill);
        filled.Artist = filled.AlbumArtist = "Rigo Dominguez Y Su Grupo Audaz";
        filled.Album = "20 Éxitos Bailables";
        db.Songs.AddRange(seed, filled);
        var album = new CanonicalAlbum
        {
            ArtistKey = "rigo dominguez y su grupo audaz",
            AlbumKey = "chiraq",
            DisplayArtist = "Rigo Dominguez y Su Grupo Audaz",
            DisplayTitle = "20 Éxitos Bailables",
            Status = CanonicalAlbumStatus.NotFound, // retired: it was never this album
        };
        db.CanonicalAlbums.Add(album);
        await db.SaveChangesAsync();
        AddFillItem(db, filled, album.Id, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var fill = Assert.Single((await Build(db, filled.Id)).Groups);

        Assert.Equal("Filled in by album completion", fill.Label);
        Assert.Equal("20 Éxitos Bailables", fill.Fill!.Album);
        Assert.Equal(seed.Id, Assert.Single(fill.Fill.Seeds).SongId);
        Assert.Equal(
            "You had “Awesome” from “CHIRAQ”. Album completion mistook that album for “20 Éxitos Bailables” and queued its tracks.",
            fill.Explanation);
    }

    [Fact]
    public async Task Build_AlbumFillWithoutAWishlistLink_StillExplainsItself()
    {
        await using var db = NewContext();
        var filled = Song($"{DownloadDir}/02 Aerodynamic.opus", "Aerodynamic", SongAcquisitionIntent.AlbumFill);
        db.Songs.Add(filled);
        await db.SaveChangesAsync();

        var result = await Build(db, filled.Id);

        var fill = Assert.Single(result.Groups);
        Assert.Equal(nameof(ProvenanceReason.AlbumFill), fill.Reason);
        Assert.Null(fill.Fill);
    }

    [Theory]
    // Taken off the playlist, still liked: the like is why it stays. The playlist is left empty, so
    // only its recorded flag says it was read.
    [InlineData(false, true, true, true, false, false, "Liked on Spotify")]
    // Still on the playlist: the playlist brought it and still has it.
    [InlineData(true, true, true, true, false, false, "From Spotify playlist “Late Night”")]
    // Taken off the playlist but not liked: nothing else claims it.
    [InlineData(false, false, false, true, false, false, "From Spotify playlist “Late Night”")]
    // The playlist was never read in full, so it not listing the track proves nothing.
    [InlineData(false, true, true, false, false, false, "From Spotify playlist “Late Night”")]
    // Liked Songs still lists it from an old sync, but the liked sweep confirmed the unlike since.
    [InlineData(false, true, false, true, false, false, "From Spotify playlist “Late Night”")]
    // Another account's Liked Songs lists this owner's item: that like is not this owner's.
    [InlineData(false, true, true, true, true, false, "From Spotify playlist “Late Night”")]
    // The playlist source was deleted. That leaves the same row as a pasted Spotify link, so the item
    // keeps reading as added by hand.
    [InlineData(false, true, true, true, false, true, "Added from a link")]
    public async Task Build_CreditsALikedTrackToTheLikeOnceItsPlaylistDropsIt(
        bool onPlaylist, bool inLikedSongs, bool likeConfirmed, bool playlistRecorded, bool likedSongsIsAnotherOwners,
        bool playlistDeleted, string expectedLabel)
    {
        var likedAt = new DateTime(2026, 11, 26, 15, 0, 0, DateTimeKind.Utc);
        var other = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
        await using var db = NewContext();
        var song = Song($"{DownloadDir}/Evil.opus", "Evil");
        // Enriched to another release's id, and the liked sweep matched another copy: only the
        // wishlist item's own track id leads to the like.
        song.SpotifyId = "sp-evil-single";
        db.Songs.Add(song);
        var playlist = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId, SourceType = WishlistSourceType.Playlist, Name = "Late Night",
            TracksRecordedAtUtc = playlistRecorded ? likedAt : null,
        };
        var liked = new WishlistSource
        {
            OwnerUserId = likedSongsIsAnotherOwners ? other : WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.LikedSongs, Name = "Liked Songs",
        };
        db.WishlistSources.AddRange(playlist, liked);
        await db.SaveChangesAsync();
        var item = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId, WishlistSource = playlist, Title = "Evil", Artist = "Doov",
            SpotifyTrackId = "sp-evil", SpotifyAddedAtUtc = likedAt.AddDays(-1),
            Status = WishlistItemStatus.Downloaded, DownloadedSongId = song.Id,
        };
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
        if (onPlaylist)
            db.WishlistSourceTracks.Add(new WishlistSourceTrack { WishlistSourceId = playlist.Id, Position = 0, WishlistItemId = item.Id });
        if (inLikedSongs)
            db.WishlistSourceTracks.Add(new WishlistSourceTrack { WishlistSourceId = liked.Id, Position = 0, WishlistItemId = item.Id });
        if (playlistDeleted)
        {
            item.WishlistSource = null; // what deleting the source does to its items
            item.WishlistSourceId = null;
        }
        // A confirmed unlike leaves the match behind as a plain page match with no date.
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = WellKnownUsers.OwnerId, SpotifyTrackId = "sp-evil", MatchedSongId = null,
            Source = likeConfirmed
                ? MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceLikedSync
                : MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceApiPage,
            SpotifyAddedAtUtc = likeConfirmed ? likedAt : null,
        });
        await db.SaveChangesAsync();

        var group = Assert.Single((await Build(db, song.Id)).Groups);

        Assert.Equal(expectedLabel, group.Label);
        if (expectedLabel == "Liked on Spotify")
        {
            var track = Assert.Single(group.Tracks);
            Assert.Equal(likedAt, track.AtUtc);
            Assert.Equal("Liked", track.AtLabel);
        }
        // Hosted services read every tenant at once, past the owner filter that hides the other
        // account's source above; they must credit the same source.
        var hosted = await SpotifySaveDates.LoadAsync(db, CancellationToken.None, allTenants: true);
        Assert.Equal(
            playlistDeleted ? null
                : expectedLabel == "Liked on Spotify" ? WishlistSourceType.LikedSongs : WishlistSourceType.Playlist,
            hosted.LinkFor(song.Id)!.Value.SourceType);
    }

    [Fact]
    public async Task Build_IgnoresIdsThatMatchNothing()
    {
        await using var db = NewContext();

        var result = await Build(db, 404);

        Assert.Null(result.Summary);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task LoadForSongsAsync_MatchesLoadAsync_ForPlaylistMovesUnlikesAndUnrelatedRows()
    {
        var likedAt = new DateTime(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
        var playlistAddedAt = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        await using var db = NewContext();

        var movedSong = Song($"{DownloadDir}/moved.opus", "Moved Track");
        movedSong.SpotifyId = "sp-moved-enriched";
        var unlikedSong = Song($"{DownloadDir}/unliked.opus", "Unliked Track");
        unlikedSong.SpotifyId = "sp-unliked";
        var matchedBySongIdOnly = Song($"{DownloadDir}/by-song.opus", "By Song Id");
        var unrelatedSong = Song($"{DownloadDir}/unrelated.opus", "Unrelated Track");
        unrelatedSong.SpotifyId = "sp-unrelated";
        db.Songs.AddRange(movedSong, unlikedSong, matchedBySongIdOnly, unrelatedSong);

        var playlist = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.Playlist,
            Name = "Late Night",
            TracksRecordedAtUtc = likedAt,
        };
        var liked = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
        };
        db.WishlistSources.AddRange(playlist, liked);
        await db.SaveChangesAsync();

        var movedItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = playlist,
            Title = "Moved Track",
            Artist = "Daft Punk",
            SpotifyTrackId = "sp-moved-item",
            SpotifyAddedAtUtc = playlistAddedAt,
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = movedSong.Id,
        };
        var unlikedItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = playlist,
            Title = "Unliked Track",
            Artist = "Daft Punk",
            SpotifyTrackId = "sp-unliked",
            SpotifyAddedAtUtc = playlistAddedAt,
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = unlikedSong.Id,
        };
        var unrelatedItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = playlist,
            Title = "Unrelated Track",
            Artist = "Other",
            SpotifyTrackId = "sp-unrelated",
            SpotifyAddedAtUtc = playlistAddedAt,
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = unrelatedSong.Id,
        };
        db.WishlistItems.AddRange(movedItem, unlikedItem, unrelatedItem);
        await db.SaveChangesAsync();

        // Moved item is no longer on playlist, now in Liked Songs; unliked item is also only in Liked Songs
        // listing, but its match row is SourceApiPage (confirmed unlike).
        db.WishlistSourceTracks.AddRange(
            new WishlistSourceTrack { WishlistSourceId = liked.Id, Position = 0, WishlistItemId = movedItem.Id },
            new WishlistSourceTrack { WishlistSourceId = liked.Id, Position = 1, WishlistItemId = unlikedItem.Id },
            new WishlistSourceTrack { WishlistSourceId = liked.Id, Position = 2, WishlistItemId = unrelatedItem.Id });

        db.SpotifyTrackLibraryMatches.AddRange(
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = "sp-moved-item",
                MatchedSongId = null,
                Source = MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyAddedAtUtc = likedAt,
            },
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = "sp-unliked",
                MatchedSongId = unlikedSong.Id,
                Source = MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceApiPage,
                SpotifyAddedAtUtc = null,
            },
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = "sp-by-song-only",
                MatchedSongId = matchedBySongIdOnly.Id,
                Source = MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyAddedAtUtc = likedAt.AddDays(-2),
            },
            new SpotifyTrackLibraryMatch
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = "sp-unrelated",
                MatchedSongId = unrelatedSong.Id,
                Source = MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceLikedSync,
                SpotifyAddedAtUtc = likedAt.AddDays(-5),
            });
        await db.SaveChangesAsync();

        var full = await SpotifySaveDates.LoadAsync(db, CancellationToken.None);
        var scoped = await SpotifySaveDates.LoadForSongsAsync(
            db,
            [movedSong.Id, unlikedSong.Id, matchedBySongIdOnly.Id],
            [movedSong.SpotifyId, unlikedSong.SpotifyId, matchedBySongIdOnly.SpotifyId],
            CancellationToken.None);

        foreach (var song in new[] { movedSong, unlikedSong, matchedBySongIdOnly })
        {
            Assert.Equal(full.LinkFor(song.Id), scoped.LinkFor(song.Id));
            Assert.Equal(
                full.SaveDateFor(song.Id, song.SpotifyId, full.LinkFor(song.Id)?.SpotifyAddedAtUtc),
                scoped.SaveDateFor(song.Id, song.SpotifyId, scoped.LinkFor(song.Id)?.SpotifyAddedAtUtc));
        }

        // Case-insensitive C# lookup after SQL filtering still matches the loaded track id.
        Assert.Equal(likedAt, scoped.SaveDateFor(movedSong.Id, "SP-MOVED-ITEM", null));
        // Unrelated rows were not loaded into the scoped instance.
        Assert.Null(scoped.LinkFor(unrelatedSong.Id));
        Assert.Null(scoped.SaveDateFor(unrelatedSong.Id, unrelatedSong.SpotifyId, null));
    }

    [Fact]
    public async Task Build_AlbumFill_SingleTrackLookup_LoadsScopedSaveDatesForOutOfBatchSeeds()
    {
        var likedAt = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Utc);
        var playlistAt = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        await using var db = NewContext();

        // Live seed: originally from a playlist, later moved to Liked Songs (and NOT in requested songIds).
        var liveSeed = Song($"{DownloadDir}/01 One More Time.opus", "One More Time");
        liveSeed.SpotifyId = "sp-omt-enriched";
        liveSeed.AcquiredAtUtc = playlistAt;

        // Soft-deleted seed: originally from a Spotify playlist (also NOT in requested songIds).
        var deletedSeed = Song($"{DownloadDir}/04 Harder Better.opus", "Harder Better");
        deletedSeed.AcquiredAtUtc = playlistAt.AddDays(-1);
        deletedSeed.SoftDelete();

        var filled = Song($"{DownloadDir}/02 Aerodynamic.opus", "Aerodynamic", SongAcquisitionIntent.AlbumFill);
        db.Songs.AddRange(liveSeed, deletedSeed, filled);

        var playlist = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.Playlist,
            Name = "Late Night",
            TracksRecordedAtUtc = likedAt,
        };
        var liked = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.LikedSongs,
            Name = "Liked Songs",
        };
        db.WishlistSources.AddRange(playlist, liked);
        var album = AddCanonicalAlbum(db);
        await db.SaveChangesAsync();

        var liveItem = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = playlist,
            Title = "One More Time",
            Artist = "Daft Punk",
            SpotifyTrackId = "sp-omt-item",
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
            SpotifyTrackId = "sp-hb-item",
            SpotifyAddedAtUtc = playlistAt.AddDays(-1),
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = deletedSeed.Id,
        };
        db.WishlistItems.AddRange(liveItem, deletedItem);
        AddFillItem(db, filled, album.Id, likedAt.AddHours(1));
        await db.SaveChangesAsync();

        db.WishlistSourceTracks.AddRange(
            new WishlistSourceTrack { WishlistSourceId = liked.Id, Position = 0, WishlistItemId = liveItem.Id },
            new WishlistSourceTrack { WishlistSourceId = playlist.Id, Position = 0, WishlistItemId = deletedItem.Id });
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SpotifyTrackId = "sp-omt-item",
            MatchedSongId = null,
            Source = MusicHoarder.Api.Spotify.SpotifyLibraryComparisonService.SourceLikedSync,
            SpotifyAddedAtUtc = likedAt,
        });
        await db.SaveChangesAsync();

        // Request ONLY the single filled track (like NowPlayingInfo Track Details).
        var singleResult = await Build(db, filled.Id);
        // Compare against requesting all three tracks together (like AlbumPage).
        var albumResult = await Build(db, liveSeed.Id, deletedSeed.Id, filled.Id);

        var singleFill = Assert.Single(singleResult.Groups);
        var albumFill = albumResult.Groups.Single(g => g.Reason == nameof(ProvenanceReason.AlbumFill));

        Assert.Equal(albumFill.Explanation, singleFill.Explanation);
        Assert.Equal(albumFill.Fill!.Seeds, singleFill.Fill!.Seeds);
        Assert.Equal(2, singleFill.Fill.Seeds.Count);
        Assert.Equal("Liked on Spotify", singleFill.Fill.Seeds[0].Label);
        Assert.Equal(likedAt, singleFill.Fill.Seeds[0].AtUtc);
        Assert.False(singleFill.Fill.Seeds[0].IsDeleted);
        Assert.Equal("From Spotify playlist “Late Night”", singleFill.Fill.Seeds[1].Label);
        Assert.True(singleFill.Fill.Seeds[1].IsDeleted);
    }

    private static Task<SongProvenanceResponse> Build(MusicHoarderDbContext db, params int[] ids) =>
        SongProvenanceService.BuildAsync(db, ids, DownloadDir, SyncedDir, AlbumTitleThreshold, CancellationToken.None);

    private static CanonicalAlbum AddCanonicalAlbum(MusicHoarderDbContext db)
    {
        var album = new CanonicalAlbum
        {
            ArtistKey = "daft punk",
            AlbumKey = "discovery",
            DisplayArtist = "Daft Punk",
            DisplayTitle = "Discovery",
            Status = CanonicalAlbumStatus.Fetched,
        };
        db.CanonicalAlbums.Add(album);
        return album;
    }

    private static void AddPlaylistItem(MusicHoarderDbContext db, int songId, string playlist, DateTime addedAt)
    {
        var source = new WishlistSource
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourceType = WishlistSourceType.Playlist,
            Name = playlist,
            SpotifyPlaylistId = $"pl-{songId}",
        };
        db.WishlistSources.Add(source);
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            WishlistSource = source,
            Title = "x",
            Artist = "Daft Punk",
            SpotifyAddedAtUtc = addedAt,
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = songId,
        });
    }

    private static void AddFillItem(MusicHoarderDbContext db, SongMetadata song, int canonicalAlbumId, DateTime createdAt) =>
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Origin = WishlistItemOrigin.AlbumCompletion,
            CanonicalAlbumId = canonicalAlbumId,
            Title = song.Title ?? "",
            Artist = "Daft Punk",
            Album = "Discovery",
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = song.Id,
            CreatedAtUtc = createdAt,
            UpdatedAtUtc = createdAt,
        });

    private static SongMetadata Song(
        string sourcePath, string title, SongAcquisitionIntent intent = SongAcquisitionIntent.Explicit) => new()
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = Path.GetExtension(sourcePath),
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = title,
            Artist = "Daft Punk",
            AlbumArtist = "Daft Punk",
            Album = "Discovery",
            AcquisitionIntent = intent,
        };

    private static MusicHoarderDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }
}
