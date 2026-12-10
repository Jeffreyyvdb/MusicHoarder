using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// The free checks' Ok, saved before Plausible existed, becomes Plausible so the probe still listens to it; an Ok a
/// probe gave, and every other verdict, stays as it is.
/// </summary>
public sealed class FreeCheckOkMigrationTests
{
    private const string Before = "20261209223618_AddSongNormalizedAlbumKeys";

    [PostgresFact]
    public async Task Only_an_ok_no_probe_made_becomes_plausible()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int freeOk, heardOk, restored, suspect, unverifiable, notChecked;
        await using (var db = database.NewContext())
        {
            var songs = new[]
            {
                Song(1, LyricsSyncStatus.Ok, 0),
                Song(2, LyricsSyncStatus.Ok, 1),
                // Restored by hand after an audio check: Corrected by the fixed probe's version, no attempt counted.
                Song(3, LyricsSyncStatus.Corrected, 0, shiftProbeVersion: 2),
                Song(4, LyricsSyncStatus.Suspect, 0),
                Song(5, LyricsSyncStatus.Unverifiable, 1),
                Song(6, LyricsSyncStatus.NotChecked, 0),
            };
            db.Songs.AddRange(songs);
            await db.SaveChangesAsync();
            (freeOk, heardOk, restored, suspect, unverifiable, notChecked) =
                (songs[0].Id, songs[1].Id, songs[2].Id, songs[3].Id, songs[4].Id, songs[5].Id);

            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Before);
            await migrator.MigrateAsync();
        }

        await using var check = database.NewContext();
        var after = await check.Songs.IgnoreQueryFilters()
            .ToDictionaryAsync(s => s.Id, s => (s.LyricsSyncStatus, s.LyricsSyncProbeAttempts, s.LyricsSyncShiftProbeVersion));
        Assert.Equal((LyricsSyncStatus.Plausible, 0, (int?)null), after[freeOk]);
        Assert.Equal((LyricsSyncStatus.Ok, 1, (int?)null), after[heardOk]);
        Assert.Equal((LyricsSyncStatus.Corrected, 0, (int?)2), after[restored]);
        Assert.Equal(LyricsSyncStatus.Suspect, after[suspect].LyricsSyncStatus);
        Assert.Equal(LyricsSyncStatus.Unverifiable, after[unverifiable].LyricsSyncStatus);
        Assert.Equal(LyricsSyncStatus.NotChecked, after[notChecked].LyricsSyncStatus);
    }

    [PostgresFact]
    public async Task Rolling_back_hands_the_previous_api_plausible_as_the_ok_it_knew()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var plausible = Song(1, LyricsSyncStatus.Plausible, 0);
        db.Songs.Add(plausible);
        await db.SaveChangesAsync();

        await db.GetService<IMigrator>().MigrateAsync(Before);

        db.ChangeTracker.Clear();
        var status = await db.Songs.IgnoreQueryFilters().Where(s => s.Id == plausible.Id).Select(s => s.LyricsSyncStatus).SingleAsync();
        Assert.Equal(LyricsSyncStatus.Ok, status);
    }

    private static SongMetadata Song(int n, LyricsSyncStatus status, int probeAttempts, int? shiftProbeVersion = null) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/music/{n}.flac",
        FileName = $"{n}.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        SyncedLyrics = "[00:10.00]a line",
        LyricsStatus = LyricsStatus.Fetched,
        LyricsSyncStatus = status,
        LyricsSyncProbeAttempts = probeAttempts,
        LyricsSyncShiftProbeVersion = shiftProbeVersion,
        LyricsSyncOffsetMs = shiftProbeVersion is null ? null : 4000,
    };
}
