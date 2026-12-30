using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Artwork;

public class ExternalCoverArtSweepBackgroundServiceTests
{
    [Fact]
    public async Task SweepsOneAttemptPerBuiltAlbumFolder()
    {
        var fs = Fs("/dest/Artist/Album A", "/dest/Artist/Album B");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/Artist/Album A/01.mp3", mbReleaseId: "mbid-a"),
            Song(2, "/dest/Artist/Album A/02.mp3"),
            Song(3, "/dest/Artist/Album B/01.mp3"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer);

        Assert.Equal(2, writer.Calls.Count);
        // The representative for Album A carries the release MBID even though track 2 lacks it.
        var albumA = writer.Calls.Single(c => c.Folder == "/dest/Artist/Album A");
        Assert.Equal("mbid-a", albumA.Query?.MusicBrainzReleaseId);
    }

    [Fact]
    public async Task ExcludesOtherLibrariesSyntheticUnreleasedDeletedAndUnbuiltRows()
    {
        var fs = Fs(
            "/dest/A/Demo", "/dest/A/Member", "/dest/A/Synthetic", "/dest/A/Unreleased", "/dest/A/Deleted", "/dest/A/Pending");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Demo/01.mp3", owner: WellKnownUsers.DemoId),
            Song(6, "/dest/A/Member/01.mp3", owner: TestUsers.FriendId),
            Song(2, "/dest/A/Synthetic/01.mp3", isSynthetic: true),
            Song(3, "/dest/A/Unreleased/01.mp3", isUnreleased: true),
            Song(4, "/dest/A/Deleted/01.mp3", deleted: true),
            Song(5, "/dest/A/Pending/01.mp3", status: LibraryBuildStatus.Pending));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer);

        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task RespectsCooldowns()
    {
        var fs = Fs("/dest/A/Future", "/dest/A/Never", "/dest/A/Due");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Future/01.mp3"),
            Song(2, "/dest/A/Never/01.mp3"),
            Song(3, "/dest/A/Due/01.mp3"));
        db.AlbumCoverFetchAttempts.AddRange(
            new AlbumCoverFetchAttempt
            {
                AlbumFolder = "/dest/A/Future",
                Status = AlbumCoverFetchStatus.Failed,
                NextRetryAfterUtc = DateTime.UtcNow.AddHours(1),
            },
            new AlbumCoverFetchAttempt
            {
                AlbumFolder = "/dest/A/Never",
                Status = AlbumCoverFetchStatus.NotFound,
                NextRetryAfterUtc = null,
            },
            new AlbumCoverFetchAttempt
            {
                AlbumFolder = "/dest/A/Due",
                Status = AlbumCoverFetchStatus.Failed,
                NextRetryAfterUtc = DateTime.UtcNow.AddHours(-1),
            });
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer);

        Assert.Equal(["/dest/A/Due"], writer.Calls.Select(c => c.Folder).ToList());
    }

    [Fact]
    public async Task NotFoundAndTransientFailuresGetDistinctCooldowns()
    {
        var fs = Fs("/dest/A/NotFound", "/dest/A/Transient");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/NotFound/01.mp3"),
            Song(2, "/dest/A/Transient/01.mp3"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnWrite = folder => folder.EndsWith("Transient")
                ? new AlbumCoverWriteResult(false, null, TransientFailure: true)
                : new AlbumCoverWriteResult(false, null),
        };
        await RunSweepAsync(db, fs, writer);

        var notFound = await db.AlbumCoverFetchAttempts.SingleAsync(a => a.AlbumFolder == "/dest/A/NotFound");
        Assert.Equal(AlbumCoverFetchStatus.NotFound, notFound.Status);
        Assert.Equal(1, notFound.AttemptCount);
        Assert.InRange(notFound.NextRetryAfterUtc!.Value, DateTime.UtcNow.AddDays(6.9), DateTime.UtcNow.AddDays(7.1));

        var transient = await db.AlbumCoverFetchAttempts.SingleAsync(a => a.AlbumFolder == "/dest/A/Transient");
        Assert.Equal(AlbumCoverFetchStatus.Failed, transient.Status);
        Assert.InRange(transient.NextRetryAfterUtc!.Value, DateTime.UtcNow.AddHours(23.9), DateTime.UtcNow.AddHours(24.1));
    }

    [Fact]
    public async Task NotFoundRetryDisabledLeavesNullNextRetry()
    {
        var fs = Fs("/dest/A/Album");
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/A/Album/01.mp3"));
        await db.SaveChangesAsync();

        await RunSweepAsync(db, fs, new ScriptedCoverWriter(), o => o.ExternalCoverArtNotFoundRetryDays = 0);

        var attempt = await db.AlbumCoverFetchAttempts.SingleAsync();
        Assert.Null(attempt.NextRetryAfterUtc);
    }

    [Fact]
    public async Task SuccessDeletesCooldownAndRecordsSourceTaggedEvent()
    {
        var fs = Fs("/dest/Artist/Album A");
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/Artist/Album A/01.mp3"));
        db.AlbumCoverFetchAttempts.Add(new AlbumCoverFetchAttempt
        {
            AlbumFolder = "/dest/Artist/Album A",
            Status = AlbumCoverFetchStatus.Failed,
            NextRetryAfterUtc = DateTime.UtcNow.AddHours(-1),
        });
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnWrite = _ => new AlbumCoverWriteResult(true, "coverartarchive"),
        };
        var written = await RunSweepAsync(db, fs, writer);

        Assert.Equal(1, written);
        Assert.Empty(await db.AlbumCoverFetchAttempts.ToListAsync());
        var evt = await db.LibraryWriteEvents.SingleAsync();
        Assert.Equal(LibraryWriteEventKind.AlbumCoverWritten, evt.Kind);
        Assert.Equal("fetched:coverartarchive", evt.NewValue);
        Assert.Equal("/dest/Artist/Album A", evt.AlbumFolder);
    }

    [Fact]
    public async Task BatchSizeCapsAttemptsPerSweep()
    {
        var fs = Fs("/dest/A/One", "/dest/A/Two", "/dest/A/Three");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/One/01.mp3"),
            Song(2, "/dest/A/Two/01.mp3"),
            Song(3, "/dest/A/Three/01.mp3"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer, o => o.ExternalCoverArtSweepBatchSize = 1);

        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task HealsHasCoverArtForFoldersWithACoverOnDisk()
    {
        // A cover written on a prior run (before the flag was populated) leaves the song with a cover
        // on disk but HasCoverArt = false. The sweep's heal pass reflects it back into the flag.
        var fs = Fs("/dest/Artist/Album A");
        fs.AddFile("/dest/Artist/Album A/cover.jpg", new MockFileData("art"));
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/Artist/Album A/01.mp3"),
            Song(2, "/dest/Artist/Album A/02.mp3"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer);

        // Folder already has a cover, so nothing is fetched — but both tracks get flagged.
        Assert.Empty(writer.Calls);
        Assert.All(await db.Songs.ToListAsync(), s => Assert.True(s.HasCoverArt));
    }

    [Fact]
    public async Task FlagsHasCoverArtWhenACoverIsFetched()
    {
        var fs = Fs("/dest/Artist/Album A");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/Artist/Album A/01.mp3"),
            Song(2, "/dest/Artist/Album A/02.mp3"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnWrite = _ => new AlbumCoverWriteResult(true, "coverartarchive"),
        };
        var written = await RunSweepAsync(db, fs, writer);

        Assert.Equal(1, written);
        Assert.All(await db.Songs.ToListAsync(), s => Assert.True(s.HasCoverArt));
    }

    [Fact]
    public async Task HealDoesNotFlagOtherLibrariesSyntheticUnreleasedDeletedOrUnbuiltRows()
    {
        var fs = Fs(
            "/dest/A/Demo", "/dest/A/Member", "/dest/A/Synthetic", "/dest/A/Unreleased", "/dest/A/Deleted", "/dest/A/Pending");
        foreach (var dir in new[] { "Demo", "Member", "Synthetic", "Unreleased", "Deleted", "Pending" })
        {
            fs.AddFile($"/dest/A/{dir}/cover.jpg", new MockFileData("art"));
        }

        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Demo/01.mp3", owner: WellKnownUsers.DemoId),
            Song(6, "/dest/A/Member/01.mp3", owner: TestUsers.FriendId),
            Song(2, "/dest/A/Synthetic/01.mp3", isSynthetic: true),
            Song(3, "/dest/A/Unreleased/01.mp3", isUnreleased: true),
            Song(4, "/dest/A/Deleted/01.mp3", deleted: true),
            Song(5, "/dest/A/Pending/01.mp3", status: LibraryBuildStatus.Pending));
        await db.SaveChangesAsync();

        await RunSweepAsync(db, fs, new ScriptedCoverWriter());

        Assert.All(await db.Songs.IgnoreQueryFilters().ToListAsync(), s => Assert.False(s.HasCoverArt));
    }

    [Fact]
    public async Task UpgradesExistingCoverArtArchiveFoldersToSpotify()
    {
        var fs = Fs("/dest/Artist/CaaAlbum", "/dest/Artist/SourceAlbum", "/dest/Artist/AlreadySpotify");
        fs.AddFile("/dest/Artist/CaaAlbum/cover.png", new MockFileData("caa"));
        fs.AddFile("/dest/Artist/SourceAlbum/cover.jpg", new MockFileData("source"));
        fs.AddFile("/dest/Artist/AlreadySpotify/cover.jpg", new MockFileData("spotify"));

        var t0 = DateTime.UtcNow.AddDays(-2);
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/Artist/CaaAlbum/01.mp3", mbReleaseId: "mbid-1"),
            Song(2, "/dest/Artist/CaaAlbum/02.mp3", spotifyId: "sp-track-1"),
            Song(3, "/dest/Artist/SourceAlbum/01.mp3"),
            Song(4, "/dest/Artist/AlreadySpotify/01.mp3"));
        db.LibraryWriteEvents.AddRange(
            CoverEvent("/dest/Artist/CaaAlbum", "fetched:coverartarchive", t0),
            CoverEvent("/dest/Artist/SourceAlbum", "written", t0),
            CoverEvent("/dest/Artist/AlreadySpotify", "fetched:coverartarchive", t0),
            CoverEvent("/dest/Artist/AlreadySpotify", "fetched:spotify", t0.AddHours(1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnReplaceWithSpotify = _ => new AlbumCoverWriteResult(true, "spotify"),
        };
        var written = await RunSweepAsync(db, fs, writer);

        Assert.Equal(1, written);
        Assert.Empty(writer.Calls);
        var upgrade = Assert.Single(writer.ReplaceCalls);
        Assert.Equal("/dest/Artist/CaaAlbum", upgrade.Folder);
        // Identifiers merged across tracks in the folder so both Spotify and MBID reach the query.
        Assert.Equal("sp-track-1", upgrade.Query.SpotifyTrackId);
        Assert.Equal("mbid-1", upgrade.Query.MusicBrainzReleaseId);

        var latestEvent = await db.LibraryWriteEvents
            .Where(e => e.AlbumFolder == "/dest/Artist/CaaAlbum")
            .OrderByDescending(e => e.WrittenAtUtc)
            .FirstAsync();
        Assert.Equal("fetched:coverartarchive", latestEvent.OldValue);
        Assert.Equal("fetched:spotify", latestEvent.NewValue);

        // Second sweep sees latest event is now fetched:spotify and does not re-attempt it.
        writer.ReplaceCalls.Clear();
        Assert.Equal(0, await RunSweepAsync(db, fs, writer));
        Assert.Empty(writer.ReplaceCalls);
    }

    [Fact]
    public async Task UpgradeMissRecordsUpgradeCooldownWithoutBreakingExistingCover()
    {
        var fs = Fs("/dest/Artist/CaaAlbum");
        fs.AddFile("/dest/Artist/CaaAlbum/cover.png", new MockFileData("caa"));
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/Artist/CaaAlbum/01.mp3"));
        db.LibraryWriteEvents.Add(CoverEvent("/dest/Artist/CaaAlbum", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnReplaceWithSpotify = _ => new AlbumCoverWriteResult(false, null),
        };
        var written = await RunSweepAsync(db, fs, writer);

        Assert.Equal(0, written);
        Assert.Single(writer.ReplaceCalls);
        var attempt = await db.AlbumCoverFetchAttempts.SingleAsync();
        Assert.Equal(AlbumCoverFetchStatus.UpgradeNotFound, attempt.Status);
        Assert.NotNull(attempt.NextRetryAfterUtc);

        // Cooldown prevents re-hammering Spotify on the next sweep.
        writer.ReplaceCalls.Clear();
        await RunSweepAsync(db, fs, writer);
        Assert.Empty(writer.ReplaceCalls);
    }

    [Fact]
    public async Task UpgradeSkippedStopsWithoutRecordingCooldowns()
    {
        var fs = Fs("/dest/Artist/CaaOne", "/dest/Artist/CaaTwo");
        fs.AddFile("/dest/Artist/CaaOne/cover.png", new MockFileData("caa"));
        fs.AddFile("/dest/Artist/CaaTwo/cover.png", new MockFileData("caa"));
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/Artist/CaaOne/01.mp3"),
            Song(2, "/dest/Artist/CaaTwo/01.mp3"));
        db.LibraryWriteEvents.AddRange(
            CoverEvent("/dest/Artist/CaaOne", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)),
            CoverEvent("/dest/Artist/CaaTwo", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnReplaceWithSpotify = _ => new AlbumCoverWriteResult(false, null, Skipped: true),
        };
        await RunSweepAsync(db, fs, writer);

        // Stops on the first Skipped response (e.g. missing Spotify credentials) and writes no cooldowns.
        Assert.Single(writer.ReplaceCalls);
        Assert.Empty(await db.AlbumCoverFetchAttempts.ToListAsync());
    }

    [Fact]
    public async Task UpgradeTransientFailureRecordsUpgradeFailedCooldown()
    {
        var fs = Fs("/dest/Artist/CaaAlbum");
        fs.AddFile("/dest/Artist/CaaAlbum/cover.png", new MockFileData("caa"));
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/Artist/CaaAlbum/01.mp3"));
        db.LibraryWriteEvents.Add(CoverEvent("/dest/Artist/CaaAlbum", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnReplaceWithSpotify = _ => new AlbumCoverWriteResult(false, null, TransientFailure: true),
        };
        var written = await RunSweepAsync(db, fs, writer);

        Assert.Equal(0, written);
        Assert.Single(writer.ReplaceCalls);
        var attempt = await db.AlbumCoverFetchAttempts.SingleAsync();
        Assert.Equal(AlbumCoverFetchStatus.UpgradeFailed, attempt.Status);
        Assert.Equal(1, attempt.AttemptCount);
        Assert.InRange(attempt.NextRetryAfterUtc!.Value, DateTime.UtcNow.AddHours(23.9), DateTime.UtcNow.AddHours(24.1));
    }

    [Fact]
    public async Task SourceCoverWriteRecordsWrittenEventWithoutOldValue()
    {
        var fs = Fs("/dest/Artist/Album A");
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/Artist/Album A/01.mp3"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnWrite = _ => new AlbumCoverWriteResult(true, "source"),
        };
        var written = await RunSweepAsync(db, fs, writer);

        Assert.Equal(1, written);
        var evt = await db.LibraryWriteEvents.SingleAsync();
        Assert.Null(evt.OldValue);
        Assert.Equal("written", evt.NewValue);
    }

    [Fact]
    public async Task RunSweepAsync_DoesNotEnumerateCoveredFolders_AndProbesEachMissingFolderOnce()
    {
        var files = new Dictionary<string, MockFileData>();
        await using var db = NewContext();

        var id = 1;
        for (var i = 0; i < 200; i++)
        {
            var dir = $"/dest/Covered/Album{i:D3}";
            files[$"{dir}/01.mp3"] = new MockFileData("audio");
            files[$"{dir}/cover.jpg"] = new MockFileData("art");
            db.Songs.Add(Song(id++, $"{dir}/01.mp3", hasCoverArt: true));
        }

        for (var i = 0; i < 5; i++)
        {
            var dir = $"/dest/MissingDue/Album{i:D2}";
            files[$"{dir}/01.mp3"] = new MockFileData("audio");
            db.Songs.Add(Song(id++, $"{dir}/01.mp3", hasCoverArt: false));
        }

        for (var i = 0; i < 5; i++)
        {
            var dir = $"/dest/MissingCooldown/Album{i:D2}";
            files[$"{dir}/01.mp3"] = new MockFileData("audio");
            db.Songs.Add(Song(id++, $"{dir}/01.mp3", hasCoverArt: false));
            db.AlbumCoverFetchAttempts.Add(new AlbumCoverFetchAttempt
            {
                AlbumFolder = dir,
                Status = AlbumCoverFetchStatus.NotFound,
                NextRetryAfterUtc = DateTime.UtcNow.AddDays(3),
            });
        }

        await db.SaveChangesAsync();

        var fs = new CountingDirectoryFileSystem(files);
        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer, o => o.ExternalCoverArtSweepBatchSize = 25);

        Assert.Equal(5, writer.Calls.Count);
        Assert.Equal(0, fs.ExistsCalls);
        Assert.Equal(0, fs.EnumeratedPaths.Count(p => p.StartsWith("/dest/Covered/", StringComparison.Ordinal)));
        Assert.Equal(0, fs.EnumeratedPaths.Count(p => p.StartsWith("/dest/MissingCooldown/", StringComparison.Ordinal)));
        Assert.Equal(5, fs.EnumeratedPaths.Count(p => p.StartsWith("/dest/MissingDue/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task LazyHealingDoesNotCountAgainstBatchSize()
    {
        var fs = Fs(
            "/dest/A/Healed1", "/dest/A/Healed2", "/dest/A/Healed3",
            "/dest/A/Missing1", "/dest/A/Missing2");
        fs.AddFile("/dest/A/Healed1/cover.jpg", new MockFileData("art"));
        fs.AddFile("/dest/A/Healed2/cover.jpg", new MockFileData("art"));
        fs.AddFile("/dest/A/Healed3/cover.jpg", new MockFileData("art"));

        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Healed1/01.mp3"),
            Song(2, "/dest/A/Healed2/01.mp3"),
            Song(3, "/dest/A/Healed3/01.mp3"),
            Song(4, "/dest/A/Missing1/01.mp3"),
            Song(5, "/dest/A/Missing2/01.mp3"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer, o => o.ExternalCoverArtSweepBatchSize = 2);

        Assert.Equal(2, writer.Calls.Count);
        var healed = await db.Songs.Where(s => s.Id <= 3).ToListAsync();
        Assert.All(healed, s => Assert.True(s.HasCoverArt));
    }

    [Fact]
    public async Task TheFoldersTrackWithASpotifyIdSpeaksForIt_ThenOneWithAReleaseMbid_ThenTheLowestId()
    {
        var fs = Fs("/dest/A/Spotify", "/dest/A/Release", "/dest/A/Plain");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Spotify/01.mp3", mbReleaseId: "mbid-s", album: "first"),
            Song(2, "/dest/A/Spotify/02.mp3", spotifyId: "sp-2", album: "second"),
            Song(3, "/dest/A/Release/01.mp3", spotifyId: "  ", album: "first"),
            Song(4, "/dest/A/Release/02.mp3", mbReleaseId: "mbid-r", album: "second"),
            Song(6, "/dest/A/Plain/02.mp3", album: "second"),
            Song(5, "/dest/A/Plain/01.mp3", album: "first"));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter { OnWrite = _ => new AlbumCoverWriteResult(true, "deezer") };
        await RunSweepAsync(db, fs, writer);

        var spotify = writer.Calls.Single(c => c.Folder == "/dest/A/Spotify");
        Assert.Equal("/source/2.mp3", spotify.AudioPath);
        // The other tracks still lend the identifiers it lacks.
        Assert.Equal(new ExternalCoverArtQuery("mbid-s", null, "Artist", "second", "sp-2"), spotify.Query);
        var release = writer.Calls.Single(c => c.Folder == "/dest/A/Release");
        Assert.Equal("/source/4.mp3", release.AudioPath);
        Assert.Equal(new ExternalCoverArtQuery("mbid-r", null, "Artist", "second", null), release.Query);
        Assert.Equal("/source/5.mp3", writer.Calls.Single(c => c.Folder == "/dest/A/Plain").AudioPath);

        var events = await db.LibraryWriteEvents.ToDictionaryAsync(e => e.AlbumFolder!);
        Assert.Equal((2, "second"), (events["/dest/A/Spotify"].SongId, events["/dest/A/Spotify"].Album));
        Assert.Equal((5, "first"), (events["/dest/A/Plain"].SongId, events["/dest/A/Plain"].Album));
        Assert.All(events.Values, e => Assert.Equal(WellKnownUsers.OwnerId, e.OwnerUserId));
        Assert.Single(events.Values.Select(e => e.RunId).Distinct());
    }

    [Fact]
    public async Task ATrackWhoseSourceWasReleasedLendsItsDestinationCopysEmbeddedArt()
    {
        var fs = Fs("/dest/A/Released");
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/A/Released/01.mp3", sourceReleased: true));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer);

        Assert.Equal("/dest/A/Released/01.mp3", Assert.Single(writer.Calls).AudioPath);
    }

    [Fact]
    public async Task ACoverFoundOnDiskCanBeUpgradedInTheSameSweep_AfterTheFlaggedOnes()
    {
        var fs = Fs("/dest/A/Healed", "/dest/A/Flagged");
        fs.AddFile("/dest/A/Healed/cover.jpg", new MockFileData("caa"));
        fs.AddFile("/dest/A/Flagged/cover.jpg", new MockFileData("caa"));
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Healed/01.mp3"),
            Song(2, "/dest/A/Flagged/01.mp3"),
            // One flagged track is enough for the whole folder to count as covered.
            Song(3, "/dest/A/Flagged/02.mp3", hasCoverArt: true));
        db.LibraryWriteEvents.AddRange(
            CoverEvent("/dest/A/Healed", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)),
            CoverEvent("/dest/A/Flagged", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer);

        Assert.Empty(writer.Calls);
        Assert.Equal(["/dest/A/Flagged", "/dest/A/Healed"], writer.ReplaceCalls.Select(c => c.Folder).ToList());
        Assert.False((await db.Songs.SingleAsync(s => s.Id == 2)).HasCoverArt);
    }

    [Fact]
    public async Task MissingFoldersSpendTheBatchBeforeUpgradesDo()
    {
        var fs = Fs("/dest/A/Missing", "/dest/A/Caa1", "/dest/A/Caa2");
        fs.AddFile("/dest/A/Caa1/cover.jpg", new MockFileData("caa"));
        fs.AddFile("/dest/A/Caa2/cover.jpg", new MockFileData("caa"));
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Missing/01.mp3"),
            Song(2, "/dest/A/Caa1/01.mp3", hasCoverArt: true),
            Song(3, "/dest/A/Caa2/01.mp3", hasCoverArt: true));
        db.LibraryWriteEvents.AddRange(
            CoverEvent("/dest/A/Caa1", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)),
            CoverEvent("/dest/A/Caa2", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer, o => o.ExternalCoverArtSweepBatchSize = 1);
        Assert.Single(writer.Calls);
        Assert.Empty(writer.ReplaceCalls);

        // The missing folder is cooling down now, so the next batch goes to the upgrades.
        writer.Calls.Clear();
        await RunSweepAsync(db, fs, writer, o => o.ExternalCoverArtSweepBatchSize = 1);
        Assert.Empty(writer.Calls);
        Assert.Equal("/dest/A/Caa1", Assert.Single(writer.ReplaceCalls).Folder);
    }

    // A batch of one shows the gone folder takes no slot; a batch of two leaves one for the upgrade probe.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AFolderThatIsGoneFromDiskIsPassedOverWithoutSpendingTheBatch(int batchSize)
    {
        var fs = Fs("/dest/A/Here");
        await using var db = NewContext();
        db.Songs.AddRange(
            Song(1, "/dest/A/Gone/01.mp3"),
            Song(2, "/dest/A/GoneCaa/01.mp3", hasCoverArt: true),
            Song(3, "/dest/A/Here/01.mp3"));
        db.LibraryWriteEvents.Add(CoverEvent("/dest/A/GoneCaa", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer, o => o.ExternalCoverArtSweepBatchSize = batchSize);

        Assert.Equal("/dest/A/Here", Assert.Single(writer.Calls).Folder);
        Assert.Empty(writer.ReplaceCalls);
        Assert.Equal("/dest/A/Here", (await db.AlbumCoverFetchAttempts.SingleAsync()).AlbumFolder);
        Assert.False((await db.Songs.SingleAsync(s => s.Id == 1)).HasCoverArt);
    }

    [Fact]
    public async Task ARepeatedMissCountsUpOnTheSameCooldownRow_AndASkippedWriteTouchesNeither()
    {
        var fs = Fs("/dest/A/Again", "/dest/A/Skipped");
        await using var db = NewContext();
        db.Songs.AddRange(Song(1, "/dest/A/Again/01.mp3"), Song(2, "/dest/A/Skipped/01.mp3"));
        db.AlbumCoverFetchAttempts.Add(new AlbumCoverFetchAttempt
        {
            AlbumFolder = "/dest/A/Again",
            Status = AlbumCoverFetchStatus.Failed,
            AttemptCount = 2,
            NextRetryAfterUtc = DateTime.UtcNow.AddHours(-1),
        });
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnWrite = folder => new AlbumCoverWriteResult(false, null, Skipped: folder.EndsWith("Skipped")),
        };
        Assert.Equal(0, await RunSweepAsync(db, fs, writer));

        Assert.Equal(2, writer.Calls.Count);
        var attempt = await db.AlbumCoverFetchAttempts.SingleAsync();
        Assert.Equal(("/dest/A/Again", 3, AlbumCoverFetchStatus.NotFound), (attempt.AlbumFolder, attempt.AttemptCount, attempt.Status));
        Assert.Empty(await db.LibraryWriteEvents.ToListAsync());
    }

    [Fact]
    public async Task ACancelledSweepKeepsWhatItAlreadyWrote()
    {
        var fs = Fs("/dest/A/One", "/dest/A/Two");
        await using var db = NewContext();
        db.Songs.AddRange(Song(1, "/dest/A/One/01.mp3"), Song(2, "/dest/A/Two/01.mp3"));
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        var writer = new ScriptedCoverWriter();
        writer.OnWrite = _ =>
        {
            if (writer.Calls.Count == 2)
                cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
            return new AlbumCoverWriteResult(true, "deezer");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunSweepAsync(db, fs, writer, ct: cts.Token));

        db.ChangeTracker.Clear();
        Assert.Equal("/dest/A/One", (await db.LibraryWriteEvents.SingleAsync()).AlbumFolder);
        Assert.True((await db.Songs.SingleAsync(s => s.Id == 1)).HasCoverArt);
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, true, false)]
    public async Task TheRegistryDecidesWhetherSpotifyReplacesArchiveCovers(
        bool spotifyOn, bool archiveOn, bool spotifyFirst, bool upgrades)
    {
        var fs = Fs("/dest/A/Caa");
        fs.AddFile("/dest/A/Caa/cover.jpg", new MockFileData("caa"));
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/A/Caa/01.mp3", hasCoverArt: true));
        db.LibraryWriteEvents.Add(CoverEvent("/dest/A/Caa", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();
        var registry = new StaticProviderRegistry()
            .Register(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, spotifyFirst ? 100 : 300, spotifyOn)
            .Register(ProviderModuleIds.CoverArtArchive, ProviderCategory.AlbumCover, 200, archiveOn);

        var writer = new ScriptedCoverWriter();
        // The option says the opposite, so only the registry can explain the outcome.
        await RunSweepAsync(db, fs, writer, o => o.EnableSpotifyCovers = !upgrades, registry);

        Assert.Equal(upgrades ? 1 : 0, writer.ReplaceCalls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutARegistryTheOptionDecidesWhetherSpotifyReplacesArchiveCovers(bool enabled)
    {
        var fs = Fs("/dest/A/Caa");
        fs.AddFile("/dest/A/Caa/cover.jpg", new MockFileData("caa"));
        await using var db = NewContext();
        db.Songs.Add(Song(1, "/dest/A/Caa/01.mp3", hasCoverArt: true));
        db.LibraryWriteEvents.Add(CoverEvent("/dest/A/Caa", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter();
        await RunSweepAsync(db, fs, writer, o => o.EnableSpotifyCovers = enabled);

        Assert.Equal(enabled ? 1 : 0, writer.ReplaceCalls.Count);
    }

    [Fact]
    public async Task OtherLibrariesSongsInTheSameFolderLendNothingAndAreNotFlagged()
    {
        await using var db = NewContext();
        await OtherLibrariesSongsInTheSameFolderLendNothingAsync(db);
    }

    [PostgresFact]
    public async Task OnPostgresOtherLibrariesSongsInTheSameFolderLendNothingAndAreNotFlagged()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        await OtherLibrariesSongsInTheSameFolderLendNothingAsync(db);
    }

    /// <summary>The heal, the fetch and the upgrade over folders the owner shares with a demo and a member row.</summary>
    private static async Task OtherLibrariesSongsInTheSameFolderLendNothingAsync(MusicHoarderDbContext db)
    {
        string[] folders = ["/dest/A/Healed", "/dest/A/Fetched", "/dest/A/Upgraded"];
        var fs = Fs(folders);
        fs.AddFile("/dest/A/Healed/cover.jpg", new MockFileData("art"));
        fs.AddFile("/dest/A/Upgraded/cover.jpg", new MockFileData("caa"));
        var id = 1;
        foreach (var folder in folders)
        {
            db.Songs.AddRange(
                Song(id++, $"{folder}/demo.mp3", owner: WellKnownUsers.DemoId, spotifyId: "sp-demo", mbReleaseId: "mbid-demo"),
                Song(id++, $"{folder}/friend.mp3", owner: TestUsers.FriendId, spotifyId: "sp-friend", mbReleaseId: "mbid-friend"),
                Song(id++, $"{folder}/own.mp3", hasCoverArt: folder.EndsWith("Upgraded")));
        }
        db.LibraryWriteEvents.Add(CoverEvent("/dest/A/Upgraded", "fetched:coverartarchive", DateTime.UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();

        var writer = new ScriptedCoverWriter
        {
            OnWrite = _ => new AlbumCoverWriteResult(true, "deezer"),
            OnReplaceWithSpotify = _ => new AlbumCoverWriteResult(true, "spotify"),
        };
        Assert.Equal(2, await RunSweepAsync(db, fs, writer));

        var ownQuery = new ExternalCoverArtQuery(null, null, "Artist", "Album");
        Assert.Equal(("/dest/A/Fetched", ownQuery, "/source/6.mp3"), Assert.Single(writer.Calls));
        Assert.Equal(("/dest/A/Upgraded", ownQuery), Assert.Single(writer.ReplaceCalls));
        db.ChangeTracker.Clear();
        var songs = await db.Songs.IgnoreQueryFilters().ToListAsync();
        Assert.All(songs, s => Assert.Equal(s.OwnerUserId == WellKnownUsers.OwnerId, s.HasCoverArt));
        Assert.All(
            await db.LibraryWriteEvents.IgnoreQueryFilters().ToListAsync(),
            e => Assert.Equal(WellKnownUsers.OwnerId, e.OwnerUserId));
    }

    private static LibraryWriteEvent CoverEvent(string folder, string newValue, DateTime writtenAtUtc) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        Kind = LibraryWriteEventKind.AlbumCoverWritten,
        WrittenAtUtc = writtenAtUtc,
        AlbumFolder = folder,
        AlbumArtist = "Artist",
        Album = "Album",
        FieldName = "Cover",
        NewValue = newValue,
    };

    private static async Task<int> RunSweepAsync(
        MusicHoarderDbContext db,
        MockFileSystem fs,
        ScriptedCoverWriter writer,
        Action<MusicEnricherOptions>? configure = null,
        IProviderRegistry? registry = null,
        CancellationToken ct = default)
    {
        var options = new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        };
        configure?.Invoke(options);

        var resolver = new CoverArtResolver(fs, new FixedEmbeddedPictureReader());
        var service = new ExternalCoverArtSweepBackgroundService(
            new FixedScopeFactory(db, fs, resolver, writer),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<ExternalCoverArtSweepBackgroundService>.Instance,
            providerRegistry: registry);

        return await service.RunSweepAsync(ct);
    }

    private static MockFileSystem Fs(params string[] directories)
    {
        var fs = new MockFileSystem();
        foreach (var dir in directories)
        {
            fs.AddDirectory(dir);
        }

        return fs;
    }

    private static SongMetadata Song(
        int id,
        string destinationPath,
        Guid? owner = null,
        bool isSynthetic = false,
        bool isUnreleased = false,
        bool deleted = false,
        LibraryBuildStatus status = LibraryBuildStatus.Done,
        string? mbReleaseId = null,
        string? spotifyId = null,
        bool hasCoverArt = false,
        bool sourceReleased = false,
        string album = "Album") => new()
        {
            Id = id,
            OwnerUserId = owner ?? WellKnownUsers.OwnerId,
            SourcePath = $"/source/{id}.mp3",
            FileName = Path.GetFileName(destinationPath),
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = "t",
            Artist = "Artist",
            AlbumArtist = "Artist",
            Album = album,
            MusicBrainzReleaseId = mbReleaseId,
            SpotifyId = spotifyId,
            DestinationPath = destinationPath,
            LibraryBuildStatus = status,
            IsSynthetic = isSynthetic,
            IsUnreleased = isUnreleased,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null,
            HasCoverArt = hasCoverArt,
            SourceReleasedAtUtc = sourceReleased ? DateTime.UtcNow : null,
        };

    private sealed class ScriptedCoverWriter : IAlbumCoverWriter
    {
        public Func<string, AlbumCoverWriteResult> OnWrite { get; set; } = _ => new AlbumCoverWriteResult(false, null);
        public Func<string, AlbumCoverWriteResult> OnReplaceWithSpotify { get; set; } = _ => new AlbumCoverWriteResult(false, null);
        public List<(string Folder, ExternalCoverArtQuery? Query, string AudioPath)> Calls { get; } = [];
        public List<(string Folder, ExternalCoverArtQuery Query)> ReplaceCalls { get; } = [];

        public Task<AlbumCoverWriteResult> WriteIfMissingAsync(
            string destinationDirectory, string sourceAudioPath, ExternalCoverArtQuery? externalQuery, bool destinationVerified = false, CancellationToken ct = default)
        {
            Calls.Add((destinationDirectory, externalQuery, sourceAudioPath));
            return Task.FromResult(OnWrite(destinationDirectory));
        }

        public Task<AlbumCoverWriteResult> ReplaceWithSpotifyAsync(
            string destinationDirectory, ExternalCoverArtQuery externalQuery, bool destinationVerified = false, CancellationToken ct = default)
        {
            ReplaceCalls.Add((destinationDirectory, externalQuery));
            return Task.FromResult(OnReplaceWithSpotify(destinationDirectory));
        }
    }

}
