using System.Collections;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Audio;
using MusicHoarder.Api.Tests.Chat;

namespace MusicHoarder.Api.Tests.Endpoints;

public class SharesEndpointsTests
{
    private static readonly Guid OtherOwnerId = Guid.Parse("99999999-9999-9999-9999-999999999999");

    [Fact]
    public async Task CreateShare_MintsToken_AndReusesActiveShareForSameSongAndScope()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time"));
            await seed.SaveChangesAsync();
        }

        await using var db = OwnerContext(options);
        var accessor = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);

        var first = Value(await SharesEndpoints.CreateShare(
            new SharesEndpoints.CreateShareRequest(1, "song"), db, accessor, CancellationToken.None));
        var token = GetProperty<string>(first, "Token");
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal("Song", GetProperty<string>(first, "Scope"));

        // Same song+scope hands back the same link instead of minting a new token.
        var second = Value(await SharesEndpoints.CreateShare(
            new SharesEndpoints.CreateShareRequest(1, "song"), db, accessor, CancellationToken.None));
        Assert.Equal(token, GetProperty<string>(second, "Token"));

        // A different scope is a different link.
        var album = Value(await SharesEndpoints.CreateShare(
            new SharesEndpoints.CreateShareRequest(1, "album"), db, accessor, CancellationToken.None));
        Assert.NotEqual(token, GetProperty<string>(album, "Token"));
    }

    [Fact]
    public async Task CreateShare_PersistsKnownSkin_UpdatesOnReshare_AndExposesOnPayload()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var song = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time");
            song.Extension = ".flac";
            song.Bitrate = 1042;
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
        }

        await using var db = OwnerContext(options);
        var accessor = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);

        // Creating with hardware skin persists it and returns it on the share view and public payload.
        var created = Value(await SharesEndpoints.CreateShare(
            new SharesEndpoints.CreateShareRequest(1, "song", "hardware"), db, accessor, CancellationToken.None));
        var token = GetProperty<string>(created, "Token");
        Assert.Equal("hardware", GetProperty<string?>(created, "Skin"));

        await using (var anon = AnonymousContext(options))
        {
            var payload = Value(await SharesEndpoints.GetSharePayload(token, anon, CancellationToken.None));
            Assert.Equal("hardware", GetProperty<string?>(payload, "Skin"));
            var track = Assert.Single(Tracks(payload));
            Assert.Equal(".flac", GetProperty<string?>(track, "Extension"));
            Assert.Equal(1042, GetProperty<int?>(track, "BitRate"));
        }

        // Omitting skin (null, e.g. older clients) preserves the existing stored skin on the token.
        var omitted = Value(await SharesEndpoints.CreateShare(
            new SharesEndpoints.CreateShareRequest(1, "song", null), db, accessor, CancellationToken.None));
        Assert.Equal(token, GetProperty<string>(omitted, "Token"));
        Assert.Equal("hardware", GetProperty<string?>(omitted, "Skin"));

        // Re-sharing with explicit "default" (or any unknown value) clears it back to default on the same token.
        var cleared = Value(await SharesEndpoints.CreateShare(
            new SharesEndpoints.CreateShareRequest(1, "song", "default"), db, accessor, CancellationToken.None));
        Assert.Equal(token, GetProperty<string>(cleared, "Token"));
        Assert.Null(GetProperty<string?>(cleared, "Skin"));

        await using (var anon = AnonymousContext(options))
        {
            var payload = Value(await SharesEndpoints.GetSharePayload(token, anon, CancellationToken.None));
            Assert.Null(GetProperty<string?>(payload, "Skin"));

            // Pin the anonymous payload's exact property set so private SongMetadata fields cannot leak.
            var payloadKeys = payload.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Select(p => p.Name).Order().ToArray();
            Assert.Equal(["Album", "Scope", "SharedSongId", "Skin", "Tracks"], payloadKeys);

            var track = Assert.Single(Tracks(payload));
            var trackKeys = track.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Select(p => p.Name).Order().ToArray();
            Assert.Equal(
            [
                "Artist",
                "BitRate",
                "DiscNumber",
                "DurationMs",
                "Extension",
                "HasCoverArt",
                "HasPlainLyrics",
                "HasSyncedLyrics",
                "HasVideo",
                "Id",
                "IsInstrumental",
                "Title",
                "TrackNumber",
                "VideoDurationSeconds",
                "VideoLetterbox",
                "VideoOffsetMs",
                "VideoPillarbox",
            ], trackKeys);
        }
    }

    [Fact]
    public async Task CreateShare_AnotherUsersSong_NotFound()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, OtherOwnerId, "Discovery", "Daft Punk"));
            await seed.SaveChangesAsync();
        }

        await using var db = OwnerContext(options);
        var accessor = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);

        var result = await SharesEndpoints.CreateShare(
            new SharesEndpoints.CreateShareRequest(1, "song"), db, accessor, CancellationToken.None);

        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task GetSharePayload_SongScope_ReturnsOnlyTheSharedTrack()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time", trackNumber: 1, syncedLyrics: "[00:01.00] one more time"));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Aerodynamic", trackNumber: 2));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok-song"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var payload = Value(await SharesEndpoints.GetSharePayload("tok-song", db, CancellationToken.None));

        Assert.Equal("Song", GetProperty<string>(payload, "Scope"));
        Assert.Equal(1, GetProperty<int>(payload, "SharedSongId"));
        var tracks = Tracks(payload);
        var track = Assert.Single(tracks);
        Assert.Equal("One More Time", GetProperty<string>(track, "Title"));
        Assert.True(GetProperty<bool>(track, "HasSyncedLyrics"));
    }

    [Fact]
    public async Task GetSharePayload_AlbumScope_ReturnsAlbumTracks_ScopedToShareOwner()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Aerodynamic", trackNumber: 2));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time", trackNumber: 1));
            // Same album tags but a different tenant, a soft-deleted row, and a duplicate — all invisible.
            seed.Songs.Add(Song(3, OtherOwnerId, "Discovery", "Daft Punk", title: "Intruder", trackNumber: 3));
            seed.Songs.Add(Song(4, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Deleted", deleted: true));
            seed.Songs.Add(Song(5, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Dupe", duplicate: true));
            // Different album by the same owner — out of scope.
            seed.Songs.Add(Song(6, TestUsers.OwnerId, "Homework", "Daft Punk", title: "Da Funk"));
            seed.SongShares.Add(Share(1, songId: 2, ShareScope.Album, "tok-album"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var payload = Value(await SharesEndpoints.GetSharePayload("tok-album", db, CancellationToken.None));

        Assert.Equal("Album", GetProperty<string>(payload, "Scope"));
        Assert.Equal("Discovery", GetProperty<string>(GetProperty<object>(payload, "Album"), "Title"));
        var tracks = Tracks(payload);
        Assert.Equal(2, tracks.Count);
        // Tracklist order, not id order.
        Assert.Equal("One More Time", GetProperty<string>(tracks[0], "Title"));
        Assert.Equal("Aerodynamic", GetProperty<string>(tracks[1], "Title"));
    }

    [Fact]
    public async Task GetSharePayload_UnknownOrRevokedToken_NotFound()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok-revoked", revoked: true));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);

        var unknown = await SharesEndpoints.GetSharePayload("no-such-token", db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)unknown).StatusCode);

        var revoked = await SharesEndpoints.GetSharePayload("tok-revoked", db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)revoked).StatusCode);
    }

    [Fact]
    public async Task GetSharedSongLyrics_OutOfScopeSong_NotFound_EvenForSameOwner()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", syncedLyrics: "[00:01.00] la"));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "Homework", "Daft Punk", syncedLyrics: "[00:02.00] da"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);

        var ok = Value(await SharesEndpoints.GetSharedSongLyrics("tok", 1, db, CancellationToken.None));
        Assert.Equal("[00:01.00] la", GetProperty<string>(ok, "Synced"));

        // Song 2 belongs to the same owner but is not covered by this share.
        var outOfScope = await SharesEndpoints.GetSharedSongLyrics("tok", 2, db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)outOfScope).StatusCode);
    }

    [Fact]
    public async Task GetSharedSongLyrics_TranscribedOnly_FallsBackToTranscription()
    {
        // The usual reason to transcribe is that LRCLIB had nothing — the share must present
        // the AI lyrics even though PreferredLyricsSource is still the Lrclib default.
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var song = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk");
            song.TranscribedSyncedLyrics = "[00:01.00] ai line";
            song.TranscribedPlainLyrics = "ai line";
            seed.Songs.Add(song);
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);

        var payload = Value(await SharesEndpoints.GetSharePayload("tok", db, CancellationToken.None));
        var track = Assert.Single(Tracks(payload));
        Assert.True(GetProperty<bool>(track, "HasSyncedLyrics"));
        Assert.True(GetProperty<bool>(track, "HasPlainLyrics"));

        var lyrics = Value(await SharesEndpoints.GetSharedSongLyrics("tok", 1, db, CancellationToken.None));
        Assert.Equal("[00:01.00] ai line", GetProperty<string?>(lyrics, "Synced"));
        Assert.Equal("ai line", GetProperty<string?>(lyrics, "Plain"));
    }

    [Fact]
    public async Task GetSharedSongLyrics_PreferredTranscribed_WinsOverLrclib()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var song = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", syncedLyrics: "[00:01.00] lrclib line");
            song.TranscribedSyncedLyrics = "[00:01.00] ai line";
            song.PreferredLyricsSource = PreferredLyricsSource.Transcribed;
            seed.Songs.Add(song);
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var lyrics = Value(await SharesEndpoints.GetSharedSongLyrics("tok", 1, db, CancellationToken.None));
        Assert.Equal("[00:01.00] ai line", GetProperty<string?>(lyrics, "Synced"));
    }

    [Fact]
    public async Task GetSharedSongLyrics_BothExist_DefaultPrefersLrclib()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var song = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", syncedLyrics: "[00:01.00] lrclib line");
            song.TranscribedSyncedLyrics = "[00:01.00] ai line";
            seed.Songs.Add(song);
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var lyrics = Value(await SharesEndpoints.GetSharedSongLyrics("tok", 1, db, CancellationToken.None));
        Assert.Equal("[00:01.00] lrclib line", GetProperty<string?>(lyrics, "Synced"));
    }

    [Fact]
    public async Task StreamSharedSong_InScope_StreamsFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"mh-share-test-{Guid.NewGuid():N}.mp3");
        await File.WriteAllBytesAsync(tempFile, [1, 2, 3]);
        try
        {
            var options = NewOptions();
            await using (var seed = new MusicHoarderDbContext(options))
            {
                seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", sourcePath: tempFile));
                seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
                await seed.SaveChangesAsync();
            }

            await using var db = AnonymousContext(options);
            var result = await SharesEndpoints.StreamSharedSong("tok", 1, null, db, new FakePcmDecoder(), CancellationToken.None);

            var stream = Assert.IsType<FileStreamHttpResult>(result);
            Assert.Equal("audio/mpeg", stream.ContentType);
            Assert.True(stream.EnableRangeProcessing);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task GetSharePayload_IncludesVideoInfo_OnlyForReadyVideos()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time", trackNumber: 1));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Aerodynamic", trackNumber: 2));
            seed.SongMusicVideos.Add(new SongMusicVideo
            {
                SongId = 1,
                Status = MusicVideoStatus.Ready,
                FilePath = "/videos/1.mp4",
                SyncOffsetMs = 1500,
                DurationSeconds = 240,
                LetterboxFraction = 0.13125,
                PillarboxFraction = 0,
            });
            // Still fetching — must not surface on the share.
            seed.SongMusicVideos.Add(new SongMusicVideo { SongId = 2, Status = MusicVideoStatus.Fetching });
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var payload = Value(await SharesEndpoints.GetSharePayload("tok", db, CancellationToken.None));

        var tracks = Tracks(payload);
        Assert.Equal(2, tracks.Count);
        Assert.True(GetProperty<bool>(tracks[0], "HasVideo"));
        Assert.Equal(1500, GetProperty<int?>(tracks[0], "VideoOffsetMs"));
        Assert.Equal(240, GetProperty<int?>(tracks[0], "VideoDurationSeconds"));
        Assert.Equal(0.13125, GetProperty<double?>(tracks[0], "VideoLetterbox"));
        Assert.Equal(0, GetProperty<double?>(tracks[0], "VideoPillarbox"));
        Assert.False(GetProperty<bool>(tracks[1], "HasVideo"));
        Assert.Null(GetProperty<int?>(tracks[1], "VideoOffsetMs"));
        Assert.Null(GetProperty<double?>(tracks[1], "VideoLetterbox"));
    }

    [Fact]
    public async Task StreamSharedSongVideo_InScope_StreamsFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"mh-share-video-test-{Guid.NewGuid():N}.mp4");
        await File.WriteAllBytesAsync(tempFile, [1, 2, 3]);
        try
        {
            var options = NewOptions();
            await using (var seed = new MusicHoarderDbContext(options))
            {
                seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk"));
                seed.Songs.Add(Song(2, TestUsers.OwnerId, "Homework", "Daft Punk"));
                seed.SongMusicVideos.Add(new SongMusicVideo
                {
                    SongId = 1,
                    Status = MusicVideoStatus.Ready,
                    FilePath = tempFile,
                });
                seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
                await seed.SaveChangesAsync();
            }

            await using var db = AnonymousContext(options);

            var result = await SharesEndpoints.StreamSharedSongVideo("tok", 1, db, CancellationToken.None);
            var stream = Assert.IsType<FileStreamHttpResult>(result);
            Assert.Equal("video/mp4", stream.ContentType);
            Assert.True(stream.EnableRangeProcessing);

            // Same owner, but not covered by this share — uniform 404.
            var outOfScope = await SharesEndpoints.StreamSharedSongVideo("tok", 2, db, CancellationToken.None);
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)outOfScope).StatusCode);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task StreamSharedSongVideo_NoReadyVideo_NotFound()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var result = await SharesEndpoints.StreamSharedSongVideo("tok", 1, db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task GetSharedSongCover_CachesResolutionAcrossRequests_AndInvalidatesOnVersionChange()
    {
        var tmpDir = Directory.CreateTempSubdirectory("mh-share-cover-");
        try
        {
            var audioPath = Path.Combine(tmpDir.FullName, "track.mp3");
            var cover1 = Path.Combine(tmpDir.FullName, "cover1.jpg");
            var cover2 = Path.Combine(tmpDir.FullName, "cover2.jpg");
            await File.WriteAllBytesAsync(audioPath, [0x00]);
            await File.WriteAllBytesAsync(cover1, [0xFF, 0xD8, 0xFF]);
            await File.WriteAllBytesAsync(cover2, [0xFF, 0xD8, 0xFF]);

            var options = NewOptions();
            await using (var seed = new MusicHoarderDbContext(options))
            {
                var song = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", sourcePath: audioPath);
                song.HasCoverArt = true;
                seed.Songs.Add(song);
                seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
                await seed.SaveChangesAsync();
            }

            var resolver = new CountingCoverResolver(new ResolvedCover { FilePath = cover1, ContentType = "image/jpeg" });
            var thumbs = new StubShareThumbnails();
            var cache = new CoverResolutionCache();

            // Cold request resolves and populates the cache.
            await using (var db1 = AnonymousContext(options))
            {
                var http1 = new DefaultHttpContext();
                var res1 = await SharesEndpoints.GetSharedSongCover("tok", 1, db1, resolver, thumbs, cache, http1, null, CancellationToken.None);
                var file1 = Assert.IsType<PhysicalFileHttpResult>(res1);
                Assert.Equal(cover1, file1.FileName);
                Assert.Equal("private, max-age=86400", http1.Response.Headers.CacheControl.ToString());
                Assert.Equal(1, resolver.ResolveCalls);
            }

            // Second request hits the warm cache without touching the resolver.
            await using (var db2 = AnonymousContext(options))
            {
                var http2 = new DefaultHttpContext();
                var res2 = await SharesEndpoints.GetSharedSongCover("tok", 1, db2, resolver, thumbs, cache, http2, null, CancellationToken.None);
                var file2 = Assert.IsType<PhysicalFileHttpResult>(res2);
                Assert.Equal(cover1, file2.FileName);
                Assert.Equal("private, max-age=86400", http2.Response.Headers.CacheControl.ToString());
                Assert.Equal(1, resolver.ResolveCalls);
            }

            // Updating CoverUpdatedAtUtc changes CoverVersionStamp.ForMedia(song) and invalidates the entry.
            await using (var updateDb = new MusicHoarderDbContext(options))
            {
                var row = await updateDb.Songs.FirstAsync(s => s.Id == 1);
                row.CoverUpdatedAtUtc = DateTime.UtcNow.AddSeconds(5);
                await updateDb.SaveChangesAsync();
            }

            resolver.Cover = new ResolvedCover { FilePath = cover2, ContentType = "image/jpeg" };
            await using (var db3 = AnonymousContext(options))
            {
                var res3 = await SharesEndpoints.GetSharedSongCover("tok", 1, db3, resolver, thumbs, cache, new DefaultHttpContext(), null, CancellationToken.None);
                var file3 = Assert.IsType<PhysicalFileHttpResult>(res3);
                Assert.Equal(cover2, file3.FileName);
                Assert.Equal(2, resolver.ResolveCalls);
            }
        }
        finally
        {
            try { tmpDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GetSharedSongCover_SkipsCachedMusicVideoFallback_WithoutInvalidatingIt()
    {
        var tmpDir = Directory.CreateTempSubdirectory("mh-share-vid-cover-");
        try
        {
            var audioPath = Path.Combine(tmpDir.FullName, "track.mp3");
            var videoThumb = Path.Combine(tmpDir.FullName, "clip.jpg");
            await File.WriteAllBytesAsync(audioPath, [0x00]);
            await File.WriteAllBytesAsync(videoThumb, [0xFF, 0xD8, 0xFF]);

            var options = NewOptions();
            string version;
            await using (var seed = new MusicHoarderDbContext(options))
            {
                var song = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", sourcePath: audioPath);
                seed.Songs.Add(song);
                seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
                await seed.SaveChangesAsync();
                version = CoverVersionStamp.ForSong(song);
            }

            var cache = new CoverResolutionCache();
            cache.Store(1, new CoverResolutionEntry(
                AudioFilePath: audioPath,
                CoverFilePath: videoThumb,
                CoverContentType: "image/jpeg",
                IdentityPath: videoThumb,
                IdentityStamp: File.GetLastWriteTimeUtc(videoThumb).Ticks,
                VideoThumbnailPath: videoThumb,
                Version: version,
                ResolvedAtUtc: DateTime.UtcNow,
                LastStatAtUtc: DateTime.UtcNow));

            var resolver = new CountingCoverResolver(null);
            await using var db = AnonymousContext(options);

            var result = await SharesEndpoints.GetSharedSongCover(
                "tok", 1, db, resolver, new StubShareThumbnails(), cache, new DefaultHttpContext(), null, CancellationToken.None);

            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
            // The authenticated cover cache entry must remain intact for GetSongCover.
            Assert.True(cache.TryGet(1, out var stillCached));
            Assert.Equal(videoThumb, stillCached?.VideoThumbnailPath);
        }
        finally
        {
            try { tmpDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ResolveSongMediaInScopeAsync_MatchesAlbumScopeAndRejectsOutOfScopeAndDuplicates()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time", trackNumber: 1));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "discovery", "daft punk", title: "Aerodynamic", trackNumber: 2));
            var dup = Song(3, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Dup", trackNumber: 3);
            dup.IsDuplicate = true;
            seed.Songs.Add(dup);
            seed.Songs.Add(Song(4, TestUsers.OwnerId, "Homework", "Daft Punk", title: "Around the World", trackNumber: 1));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "album-tok"));
            seed.SongShares.Add(Share(2, songId: 1, ShareScope.Song, "song-tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        Assert.Equal(1, (await SharesEndpoints.ResolveSongMediaInScopeAsync(db, "album-tok", 1, CancellationToken.None))?.Id);
        Assert.Equal(2, (await SharesEndpoints.ResolveSongMediaInScopeAsync(db, "album-tok", 2, CancellationToken.None))?.Id);
        Assert.Null(await SharesEndpoints.ResolveSongMediaInScopeAsync(db, "album-tok", 3, CancellationToken.None));
        Assert.Null(await SharesEndpoints.ResolveSongMediaInScopeAsync(db, "album-tok", 4, CancellationToken.None));

        Assert.Equal(1, (await SharesEndpoints.ResolveSongMediaInScopeAsync(db, "song-tok", 1, CancellationToken.None))?.Id);
        Assert.Null(await SharesEndpoints.ResolveSongMediaInScopeAsync(db, "song-tok", 2, CancellationToken.None));
    }

    [Fact]
    public async Task AlbumScopePointLookups_ResolveInScopeTracks_AndRejectOutOfScopeDuplicatesAndBlankAlbum()
    {
        var tmpDir = Directory.CreateTempSubdirectory("mh-share-point-");
        try
        {
            var audio1 = Path.Combine(tmpDir.FullName, "1.mp3");
            var audio2 = Path.Combine(tmpDir.FullName, "2.mp3");
            var video2 = Path.Combine(tmpDir.FullName, "2.mp4");
            await File.WriteAllBytesAsync(audio1, [1, 2, 3]);
            await File.WriteAllBytesAsync(audio2, [4, 5, 6]);
            await File.WriteAllBytesAsync(video2, [7, 8, 9]);

            var options = NewOptions();
            await using (var seed = new MusicHoarderDbContext(options))
            {
                seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time", trackNumber: 1, sourcePath: audio1, syncedLyrics: "[00:01.00] one"));
                seed.Songs.Add(Song(2, TestUsers.OwnerId, "discovery", "daft punk", title: "Aerodynamic", trackNumber: 2, sourcePath: audio2, syncedLyrics: "[00:02.00] aero"));
                seed.Songs.Add(Song(3, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Dup", trackNumber: 3, duplicate: true, syncedLyrics: "[00:03.00] dup"));
                seed.Songs.Add(Song(4, TestUsers.OwnerId, "Homework", "Daft Punk", title: "Da Funk", trackNumber: 1, syncedLyrics: "[00:04.00] funk"));
                seed.Songs.Add(Song(5, OtherOwnerId, "Discovery", "Daft Punk", title: "Other", trackNumber: 1, syncedLyrics: "[00:05.00] other"));
                seed.Songs.Add(Song(6, TestUsers.OwnerId, "   ", "Daft Punk", title: "Blank Album Anchor", sourcePath: audio1, syncedLyrics: "[00:06.00] blank"));
                seed.Songs.Add(Song(7, TestUsers.OwnerId, "   ", "Daft Punk", title: "Blank Album Other", sourcePath: audio2, syncedLyrics: "[00:07.00] blank2"));
                seed.SongMusicVideos.Add(new SongMusicVideo { SongId = 2, Status = MusicVideoStatus.Ready, FilePath = video2 });
                seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "album-tok"));
                seed.SongShares.Add(Share(2, songId: 1, ShareScope.Song, "song-tok"));
                seed.SongShares.Add(Share(3, songId: 6, ShareScope.Album, "blank-album-tok"));
                await seed.SaveChangesAsync();
            }

            await using var db = AnonymousContext(options);
            var accessor = new TestCurrentUserAccessor(user: null);
            using var tracker = new ShareVisitTracker();

            // Non-anchor track in same album (case-insensitive) succeeds across all single-song handlers.
            Assert.IsType<FileStreamHttpResult>(await SharesEndpoints.StreamSharedSong("album-tok", 2, null, db, new FakePcmDecoder(), CancellationToken.None));
            var lyrics = Value(await SharesEndpoints.GetSharedSongLyrics("album-tok", 2, db, CancellationToken.None));
            Assert.Equal("[00:02.00] aero", GetProperty<string?>(lyrics, "Synced"));
            Assert.IsType<FileStreamHttpResult>(await SharesEndpoints.StreamSharedSongVideo("album-tok", 2, db, CancellationToken.None));
            Assert.IsType<NoContent>(await SharesEndpoints.RecordSharePlay("album-tok", 2, Http(), db, accessor, tracker, CancellationToken.None));

            // Duplicate, other album, and other owner tracks return uniform 404.
            foreach (var badId in new[] { 3, 4, 5 })
            {
                Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.StreamSharedSong("album-tok", badId, null, db, new FakePcmDecoder(), CancellationToken.None)).StatusCode);
                Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.GetSharedSongLyrics("album-tok", badId, db, CancellationToken.None)).StatusCode);
                Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.StreamSharedSongVideo("album-tok", badId, db, CancellationToken.None)).StatusCode);
                Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.RecordSharePlay("album-tok", badId, Http(), db, accessor, tracker, CancellationToken.None)).StatusCode);
            }

            // Song-scope rejects non-anchor tracks even in the same album.
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.StreamSharedSong("song-tok", 2, null, db, new FakePcmDecoder(), CancellationToken.None)).StatusCode);
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.GetSharedSongLyrics("song-tok", 2, db, CancellationToken.None)).StatusCode);
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.StreamSharedSongVideo("song-tok", 2, db, CancellationToken.None)).StatusCode);
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.RecordSharePlay("song-tok", 2, Http(), db, accessor, tracker, CancellationToken.None)).StatusCode);

            // Album-scope share anchored on a blank-album track returns only the anchor track.
            var blankPayload = Value(await SharesEndpoints.GetSharePayload("blank-album-tok", db, CancellationToken.None));
            Assert.Equal(6, GetProperty<int>(Assert.Single(Tracks(blankPayload)), "Id"));
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.GetSharedSongLyrics("blank-album-tok", 7, db, CancellationToken.None)).StatusCode);
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.RecordSharePlay("blank-album-tok", 7, Http(), db, accessor, tracker, CancellationToken.None)).StatusCode);
        }
        finally
        {
            try { tmpDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DuplicateAnchorTrack_RemainsReachableAcrossAllPublicShareEndpoints()
    {
        var tmpDir = Directory.CreateTempSubdirectory("mh-share-dup-anchor-");
        try
        {
            var audioPath = Path.Combine(tmpDir.FullName, "anchor.mp3");
            var videoPath = Path.Combine(tmpDir.FullName, "anchor.mp4");
            await File.WriteAllBytesAsync(audioPath, [1, 2, 3]);
            await File.WriteAllBytesAsync(videoPath, [4, 5, 6]);

            var options = NewOptions();
            await using (var seed = new MusicHoarderDbContext(options))
            {
                seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Anchor Dup", trackNumber: 1, sourcePath: audioPath, syncedLyrics: "[00:01.00] anchor", duplicate: true));
                seed.Songs.Add(Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Clean Track", trackNumber: 2));
                seed.Songs.Add(Song(3, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Other Dup", trackNumber: 3, duplicate: true));
                seed.SongMusicVideos.Add(new SongMusicVideo { SongId = 1, Status = MusicVideoStatus.Ready, FilePath = videoPath });
                seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "dup-tok"));
                await seed.SaveChangesAsync();
            }

            await using var db = AnonymousContext(options);
            var accessor = new TestCurrentUserAccessor(user: null);
            using var tracker = new ShareVisitTracker();

            var payload = Value(await SharesEndpoints.GetSharePayload("dup-tok", db, CancellationToken.None));
            var trackIds = Tracks(payload).Select(t => GetProperty<int>(t, "Id")).ToArray();
            Assert.Equal([1, 2], trackIds);

            Assert.IsType<FileStreamHttpResult>(await SharesEndpoints.StreamSharedSong("dup-tok", 1, null, db, new FakePcmDecoder(), CancellationToken.None));
            var lyrics = Value(await SharesEndpoints.GetSharedSongLyrics("dup-tok", 1, db, CancellationToken.None));
            Assert.Equal("[00:01.00] anchor", GetProperty<string?>(lyrics, "Synced"));
            Assert.IsType<FileStreamHttpResult>(await SharesEndpoints.StreamSharedSongVideo("dup-tok", 1, db, CancellationToken.None));
            Assert.IsType<NoContent>(await SharesEndpoints.RecordSharePlay("dup-tok", 1, Http(), db, accessor, tracker, CancellationToken.None));

            // Non-anchor duplicate remains hidden.
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.GetSharedSongLyrics("dup-tok", 3, db, CancellationToken.None)).StatusCode);
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)await SharesEndpoints.RecordSharePlay("dup-tok", 3, Http(), db, accessor, tracker, CancellationToken.None)).StatusCode);
        }
        finally
        {
            try { tmpDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GetSharePayload_ProjectsTranscribedLyricsAndInstrumentalFlagsAccurately()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            // Track 1: official synced only.
            var t1 = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Official", trackNumber: 1, syncedLyrics: "[00:01.00] hi");
            t1.LyricsStatus = LyricsStatus.Fetched;

            // Track 2: preferred transcribed plain only (official synced exists, so transcribed must win).
            var t2 = Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Pref Transcribed", trackNumber: 2, syncedLyrics: "[00:01.00] official");
            t2.LyricsStatus = LyricsStatus.Fetched;
            t2.TranscribedPlainLyrics = "transcribed plain";
            t2.PreferredLyricsSource = PreferredLyricsSource.Transcribed;

            // Track 3: LRCLIB says instrumental — outranks stored transcription.
            var t3 = Song(3, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Lrclib Instrumental", trackNumber: 3);
            t3.LyricsStatus = LyricsStatus.Instrumental;
            t3.TranscribedSyncedLyrics = "[00:01.00] stray";

            // Track 4: AI marked instrumental with no words.
            var t4 = Song(4, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Ai Instrumental", trackNumber: 4);
            t4.IsInstrumental = true;

            seed.Songs.AddRange(t1, t2, t3, t4);
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "flags-tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var payload = Value(await SharesEndpoints.GetSharePayload("flags-tok", db, CancellationToken.None));
        var tracks = Tracks(payload);
        Assert.Equal(4, tracks.Count);

        Assert.True(GetProperty<bool>(tracks[0], "HasSyncedLyrics"));
        Assert.False(GetProperty<bool>(tracks[0], "HasPlainLyrics"));
        Assert.False(GetProperty<bool>(tracks[0], "IsInstrumental"));

        Assert.False(GetProperty<bool>(tracks[1], "HasSyncedLyrics"));
        Assert.True(GetProperty<bool>(tracks[1], "HasPlainLyrics"));
        Assert.False(GetProperty<bool>(tracks[1], "IsInstrumental"));

        Assert.False(GetProperty<bool>(tracks[2], "HasSyncedLyrics"));
        Assert.False(GetProperty<bool>(tracks[2], "HasPlainLyrics"));
        Assert.True(GetProperty<bool>(tracks[2], "IsInstrumental"));

        Assert.False(GetProperty<bool>(tracks[3], "HasSyncedLyrics"));
        Assert.False(GetProperty<bool>(tracks[3], "HasPlainLyrics"));
        Assert.True(GetProperty<bool>(tracks[3], "IsInstrumental"));
    }

    [Fact]
    public async Task GetSharedSongLyrics_ComputesProvenance_AndSuppressesStaleOrInstrumentalTranslations()
    {
        const string freshSynced = "[00:01.00] bonjour";
        var freshHash = SongMetadata.ComputeLyricsFingerprint(freshSynced);

        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            // Track 1: fresh translation + AI-enhanced LRCLIB shift.
            var fresh = Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Fresh", trackNumber: 1, syncedLyrics: freshSynced);
            fresh.LyricsSyncOffsetMs = 250;
            fresh.LyricsTranslationStatus = LyricsTranslationStatus.Completed;
            fresh.LyricsTranslationSourceHash = freshHash;
            fresh.RomanizedSyncedLyrics = "[00:01.00] bon-zhoor";
            fresh.TranslatedSyncedLyrics = "[00:01.00] hello";
            fresh.DetectedLyricsLanguage = "fr";

            // Track 2: stale translation (hash does not match current lyrics) + AI-generated transcription.
            var stale = Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Stale", trackNumber: 2);
            stale.TranscribedSyncedLyrics = "[00:01.00] changed words";
            stale.LyricsTranslationStatus = LyricsTranslationStatus.Completed;
            stale.LyricsTranslationSourceHash = freshHash;
            stale.RomanizedSyncedLyrics = "[00:01.00] old romaji";
            stale.TranslatedSyncedLyrics = "[00:01.00] old translation";
            stale.DetectedLyricsLanguage = "ja";

            // Track 3: instrumental suppresses even a completed translation.
            var inst = Song(3, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Instrumental", trackNumber: 3);
            inst.LyricsStatus = LyricsStatus.Instrumental;
            inst.LyricsTranslationStatus = LyricsTranslationStatus.Completed;
            inst.LyricsTranslationSourceHash = null;
            inst.TranslatedPlainLyrics = "should not appear";
            inst.DetectedLyricsLanguage = "en";

            seed.Songs.AddRange(fresh, stale, inst);
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "lyrics-tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);

        var okFresh = Value(await SharesEndpoints.GetSharedSongLyrics("lyrics-tok", 1, db, CancellationToken.None));
        Assert.Equal("AiEnhanced", GetProperty<string>(okFresh, "LyricsProvenance"));
        Assert.False(GetProperty<bool>(okFresh, "IsInstrumental"));
        Assert.Equal("[00:01.00] bon-zhoor", GetProperty<string?>(okFresh, "RomanizedSynced"));
        Assert.Equal("[00:01.00] hello", GetProperty<string?>(okFresh, "TranslatedSynced"));
        Assert.Equal("fr", GetProperty<string?>(okFresh, "DetectedLanguage"));

        var okStale = Value(await SharesEndpoints.GetSharedSongLyrics("lyrics-tok", 2, db, CancellationToken.None));
        Assert.Equal("AiGenerated", GetProperty<string>(okStale, "LyricsProvenance"));
        Assert.Null(GetProperty<string?>(okStale, "RomanizedSynced"));
        Assert.Null(GetProperty<string?>(okStale, "TranslatedSynced"));
        Assert.Null(GetProperty<string?>(okStale, "DetectedLanguage"));

        var okInst = Value(await SharesEndpoints.GetSharedSongLyrics("lyrics-tok", 3, db, CancellationToken.None));
        Assert.True(GetProperty<bool>(okInst, "IsInstrumental"));
        Assert.Null(GetProperty<string?>(okInst, "TranslatedPlain"));
        Assert.Null(GetProperty<string?>(okInst, "DetectedLanguage"));
    }

    [Fact]
    public void ShareProjectionSql_ProjectsOnlyRequiredColumns_AndFiltersSingleRowById()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseNpgsql("Host=unused")
                .Options);

        var albumQuery = SharesEndpoints.WhereInAlbumShare(db, TestUsers.OwnerId, "discovery", "daft punk");

        // 1. Tracklist projection omits Fingerprint, LastWrittenTagsJson, and raw lyric blobs,
        //    and guards Transcribed* columns with CASE WHEN HasTranscribedLyrics.
        var tracklistSql = SharesEndpoints.ProjectTracklist(albumQuery).ToQueryString();
        foreach (var omitted in new[]
        {
            "Fingerprint", "LastWrittenTagsJson", "SyncedLyrics", "PlainLyrics",
            "RomanizedSyncedLyrics", "RomanizedPlainLyrics", "TranslatedSyncedLyrics", "TranslatedPlainLyrics",
        })
        {
            Assert.DoesNotContain($"\"{omitted}\"", tracklistSql, StringComparison.Ordinal);
        }
        Assert.Contains("\"HasTranscribedLyrics\"", tracklistSql, StringComparison.Ordinal);
        Assert.Contains("CASE", tracklistSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(", s.\"TranscribedSyncedLyrics\"", tracklistSql, StringComparison.Ordinal);
        Assert.DoesNotContain(", s.\"TranscribedPlainLyrics\"", tracklistSql, StringComparison.Ordinal);

        // 2. Stream point lookup projects only DestinationPath and SourcePath and filters by s.Id.
        var streamSql = SharesEndpoints.ProjectStreamPaths(albumQuery.Where(s => s.Id == 42)).ToQueryString();
        Assert.Contains("\"DestinationPath\"", streamSql, StringComparison.Ordinal);
        Assert.Contains("\"SourcePath\"", streamSql, StringComparison.Ordinal);
        Assert.Contains("\"Id\" = 42", streamSql, StringComparison.Ordinal);
        foreach (var omitted in new[] { "Fingerprint", "LastWrittenTagsJson", "SyncedLyrics", "PlainLyrics", "Title" })
            Assert.DoesNotContain($"\"{omitted}\"", streamSql, StringComparison.Ordinal);

        // 3. Lyrics point lookup omits heavy non-lyrics columns and filters by s.Id.
        var lyricsSql = SharesEndpoints.ProjectLyrics(albumQuery.Where(s => s.Id == 42)).ToQueryString();
        Assert.Contains("\"Id\" = 42", lyricsSql, StringComparison.Ordinal);
        Assert.Contains("\"SyncedLyrics\"", lyricsSql, StringComparison.Ordinal);
        foreach (var omitted in new[] { "Fingerprint", "LastWrittenTagsJson", "DestinationPath", "SourcePath" })
            Assert.DoesNotContain($"\"{omitted}\"", lyricsSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevokeShare_DisablesTheLink()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
            await seed.SaveChangesAsync();
        }

        await using (var ownerDb = OwnerContext(options))
        {
            var result = await SharesEndpoints.RevokeShare(1, ownerDb, CancellationToken.None);
            Assert.IsType<NoContent>(result);
        }

        await using var db = AnonymousContext(options);
        var payload = await SharesEndpoints.GetSharePayload("tok", db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)payload).StatusCode);
    }

    // ── Visit beacons ───────────────────────────────────────────────────────────────────────

    private const string Browser =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1";

    [Fact]
    public async Task RecordShareVisit_CountsAnAnonymousOpen_WithTheForwardedClientsSource()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var accessor = new TestCurrentUserAccessor(user: null);
        using var tracker = new ShareVisitTracker();

        var result = await SharesEndpoints.RecordShareVisit(
            "tok", new SharesEndpoints.ShareVisitRequest("https://www.tiktok.com/"),
            Http(forwardedFor: "203.0.113.9, 10.0.0.2"), db, accessor, tracker,
            TestChat.Service(db), NullLogger<ChatService>.Instance, CancellationToken.None);

        Assert.IsType<NoContent>(result);
        var visit = Assert.Single(await db.ShareVisits.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(ShareVisitKind.View, visit.Kind);
        Assert.Equal("TikTok", visit.Source);
    }

    [Fact]
    public async Task RecordShareVisit_UnknownOrRevokedToken_NotFound()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok-revoked", revoked: true));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var accessor = new TestCurrentUserAccessor(user: null);
        using var tracker = new ShareVisitTracker();

        foreach (var token in new[] { "nope", "tok-revoked" })
        {
            var result = await SharesEndpoints.RecordShareVisit(
                token, null, Http(), db, accessor, tracker,
                TestChat.Service(db), NullLogger<ChatService>.Instance, CancellationToken.None);
            Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
        }
        Assert.Empty(await db.ShareVisits.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task RecordSharePlay_CountsOnlyTracksTheShareCovers()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", trackNumber: 1));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", trackNumber: 2));
            seed.Songs.Add(Song(3, TestUsers.OwnerId, "Homework", "Daft Punk"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "tok"));
            await seed.SaveChangesAsync();
        }

        await using var db = AnonymousContext(options);
        var accessor = new TestCurrentUserAccessor(user: null);
        using var tracker = new ShareVisitTracker();

        Assert.IsType<NoContent>(await SharesEndpoints.RecordSharePlay("tok", 2, Http(), db, accessor, tracker, CancellationToken.None));

        var outOfScope = await SharesEndpoints.RecordSharePlay("tok", 3, Http(), db, accessor, tracker, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)outOfScope).StatusCode);

        var play = Assert.Single(await db.ShareVisits.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(ShareVisitKind.Play, play.Kind);
        Assert.Equal(2, play.SongId);
    }

    // ── Stats ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListShareStats_IncludesRevokedLinks_WithTheirTotals_AndOnlyTheCallersOwn()
    {
        var now = DateTime.UtcNow;
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time"));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "Homework", "Daft Punk", title: "Da Funk"));
            seed.Songs.Add(Song(3, OtherOwnerId, "Else", "Someone"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "live", createdAtUtc: now.AddDays(-1)));
            seed.SongShares.Add(Share(2, songId: 2, ShareScope.Album, "dead", revoked: true, createdAtUtc: now.AddDays(-5)));
            seed.SongShares.Add(new SongShare
            {
                Id = 3, OwnerUserId = OtherOwnerId, SongId = 3, Scope = ShareScope.Song, Token = "theirs",
                CreatedAtUtc = now,
            });
            seed.ShareVisits.AddRange(
                Visit(1, ShareVisitKind.View, "a", now.AddHours(-3)),
                Visit(1, ShareVisitKind.View, "a", now.AddHours(-1)),
                Visit(1, ShareVisitKind.View, "b", now.AddHours(-2)),
                Visit(1, ShareVisitKind.Play, "a", now.AddHours(-1), songId: 1),
                Visit(2, ShareVisitKind.View, "c", now.AddDays(-4)),
                Visit(3, ShareVisitKind.View, "z", now, owner: OtherOwnerId));
            await seed.SaveChangesAsync();
        }

        await using var db = OwnerContext(options);
        var rows = Assert.IsAssignableFrom<IEnumerable<SharesEndpoints.ShareStatsRow>>(
            Value(await SharesEndpoints.ListShareStats(db, CancellationToken.None))).ToList();

        // Newest first; the other owner's link is not there.
        Assert.Equal([1, 2], rows.Select(r => r.Id));

        var live = rows[0];
        Assert.Equal("One More Time", live.Title);
        Assert.Null(live.RevokedAtUtc);
        Assert.Equal(3, live.Views);
        Assert.Equal(2, live.Visitors);
        Assert.Equal(1, live.Plays);
        Assert.Equal(now.AddHours(-1), live.LastViewedAtUtc);

        var dead = rows[1];
        Assert.NotNull(dead.RevokedAtUtc);
        Assert.Equal("Album", dead.Scope);
        Assert.Equal(1, dead.Views);
        Assert.Equal(0, dead.Plays);
    }

    [Fact]
    public async Task GetShareStats_BuildsTheDailySeriesFromTheCreationDay_InTheCallersTimeZone()
    {
        var now = DateTime.UtcNow;
        var late = now.Date.AddDays(-1).AddHours(23).AddMinutes(30); // yesterday 23:30 UTC
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time"));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Song, "tok", createdAtUtc: now.AddDays(-3)));
            seed.ShareVisits.Add(Visit(1, ShareVisitKind.View, "a", late));
            await seed.SaveChangesAsync();
        }

        await using var db = OwnerContext(options);

        var utc = (SharesEndpoints.ShareStatsDetail)Value(
            await SharesEndpoints.GetShareStats(1, db, days: 30, tzOffsetMinutes: 0, CancellationToken.None));
        Assert.Equal(4, utc.Daily.Count); // the creation day through today, not 30 days of zeros
        Assert.Equal(DateOnly.FromDateTime(now.AddDays(-3)), utc.Daily[0].Date);
        Assert.Equal(DateOnly.FromDateTime(now), utc.Daily[^1].Date);
        Assert.Equal(1, utc.Daily.Single(d => d.Date == DateOnly.FromDateTime(late)).Views);

        // UTC+1 (getTimezoneOffset() == -60): 23:30 UTC is already the next local day.
        var cet = (SharesEndpoints.ShareStatsDetail)Value(
            await SharesEndpoints.GetShareStats(1, db, days: 30, tzOffsetMinutes: -60, CancellationToken.None));
        Assert.Equal(1, cet.Daily.Single(d => d.Date == DateOnly.FromDateTime(late.AddHours(1))).Views);
        Assert.Equal(0, cet.Daily.SingleOrDefault(d => d.Date == DateOnly.FromDateTime(late))?.Views ?? 0);
    }

    [Fact]
    public async Task GetShareStats_BreaksOpensDownBySource_AndPlaysByTrack()
    {
        var now = DateTime.UtcNow;
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "One More Time", trackNumber: 1));
            seed.Songs.Add(Song(2, TestUsers.OwnerId, "Discovery", "Daft Punk", title: "Aerodynamic", trackNumber: 2));
            seed.SongShares.Add(Share(1, songId: 1, ShareScope.Album, "tok", createdAtUtc: now.AddDays(-1)));
            seed.ShareVisits.AddRange(
                Visit(1, ShareVisitKind.View, "a", now, source: "TikTok"),
                Visit(1, ShareVisitKind.View, "b", now, source: "TikTok"),
                Visit(1, ShareVisitKind.View, "c", now, source: null),
                Visit(1, ShareVisitKind.View, "d", now, source: "Instagram"),
                Visit(1, ShareVisitKind.Play, "a", now, songId: 2),
                Visit(1, ShareVisitKind.Play, "b", now, songId: 2),
                Visit(1, ShareVisitKind.Play, "b", now, songId: 1));
            await seed.SaveChangesAsync();
        }

        await using var db = OwnerContext(options);
        var detail = (SharesEndpoints.ShareStatsDetail)Value(
            await SharesEndpoints.GetShareStats(1, db, days: null, tzOffsetMinutes: null, CancellationToken.None));

        Assert.Equal(4, detail.Share.Views);
        Assert.Equal(3, detail.Share.Plays);
        Assert.Equal(
            [("TikTok", 2), ("Instagram", 1), (null, 1)],
            detail.Sources.Select(s => (s.Source, s.Views)));
        Assert.Equal(
            [("Aerodynamic", 2), ("One More Time", 1)],
            detail.Tracks.Select(t => (t.Title, t.Plays)));
    }

    [Fact]
    public async Task GetShareStats_AnotherOwnersLink_NotFound()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(Song(1, OtherOwnerId, "Else", "Someone"));
            seed.SongShares.Add(new SongShare
            {
                Id = 1, OwnerUserId = OtherOwnerId, SongId = 1, Scope = ShareScope.Song, Token = "theirs",
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = OwnerContext(options);
        var result = await SharesEndpoints.GetShareStats(1, db, null, null, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

    /// <summary>Context as the signed-in owner — the EF query filter scopes to their rows.</summary>
    private static MusicHoarderDbContext OwnerContext(DbContextOptions<MusicHoarderDbContext> options) =>
        new(options, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser));

    /// <summary>
    /// Context as an anonymous visitor: the accessor exists but has no user, so the query filter
    /// resolves to OwnerUserId == Guid.Empty (zero rows) — the production condition the public
    /// share endpoints must survive via IgnoreQueryFilters.
    /// </summary>
    private static MusicHoarderDbContext AnonymousContext(DbContextOptions<MusicHoarderDbContext> options) =>
        new(options, new TestCurrentUserAccessor(user: null));

    private static SongMetadata Song(
        int id,
        Guid ownerId,
        string? album,
        string? artist,
        string? title = null,
        int? trackNumber = null,
        string? syncedLyrics = null,
        string? sourcePath = null,
        bool deleted = false,
        bool duplicate = false) => new()
        {
            Id = id,
            OwnerUserId = ownerId,
            SourcePath = sourcePath ?? $"/music/{id}.mp3",
            FileSizeBytes = 1000,
            FileName = $"{id}.mp3",
            Extension = ".mp3",
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Album = album,
            Artist = artist,
            AlbumArtist = artist,
            Title = title ?? $"Track {id}",
            TrackNumber = trackNumber,
            SyncedLyrics = syncedLyrics,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null,
            IsDuplicate = duplicate,
        };

    private static SongShare Share(
        int id,
        int songId,
        ShareScope scope,
        string token,
        bool revoked = false,
        DateTime? createdAtUtc = null) => new()
        {
            Id = id,
            OwnerUserId = TestUsers.OwnerId,
            SongId = songId,
            Scope = scope,
            Token = token,
            CreatedAtUtc = createdAtUtc ?? DateTime.UtcNow,
            RevokedAtUtc = revoked ? DateTime.UtcNow : null,
        };

    private static ShareVisit Visit(
        int shareId,
        ShareVisitKind kind,
        string visitorKey,
        DateTime atUtc,
        int? songId = null,
        string? source = null,
        Guid? owner = null) => new()
        {
            ShareId = shareId,
            OwnerUserId = owner ?? TestUsers.OwnerId,
            Kind = kind,
            SongId = songId,
            VisitorKey = visitorKey,
            OccurredAtUtc = atUtc,
            Source = source,
        };

    private static HttpContext Http(string? forwardedFor = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.UserAgent = Browser;
        if (forwardedFor is not null)
            http.Request.Headers["X-Forwarded-For"] = forwardedFor;
        return http;
    }

    private static List<object> Tracks(object payload) =>
        ((IEnumerable)GetProperty<object>(payload, "Tracks")).Cast<object>().ToList();

    private static object Value(IResult result)
        => result.GetType().GetProperty("Value")!.GetValue(result)!;

    private static T GetProperty<T>(object obj, string name)
    {
        var prop = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException($"Property '{name}' not found on {obj.GetType()}");
        return (T)prop.GetValue(obj)!;
    }

    private sealed class CountingCoverResolver(ResolvedCover? cover) : ICoverArtResolver
    {
        public ResolvedCover? Cover { get; set; } = cover;
        public int ResolveCalls { get; private set; }

        public ResolvedCover? Resolve(string audioFilePath)
        {
            ResolveCalls++;
            return Cover;
        }

        public bool DirectoryHasCoverImage(string? directory) => false;
    }

    private sealed class StubShareThumbnails : ICoverThumbnailService
    {
        public string CacheDirectory => "/cache";
        public int ClampToBucket(int requestedSize) => requestedSize;
        public string? GetCachedPath(string identityPath, long identityStamp, int requestedSize) => null;
        public ResolvedCover? TryGetCachedThumbnail(string identityPath, int size) => null;
        public Task<ResolvedCover?> GetThumbnailAsync(ResolvedCover source, string identityPath, int size, CancellationToken ct = default) =>
            Task.FromResult<ResolvedCover?>(null);
        public void Prewarm(ResolvedCover source, string identityPath) { }
    }
}
