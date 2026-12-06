using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

public sealed class DownloadedRequestPathMigrationTests
{
    private const string Before = "20261203175500_AddSpotifyLikeMirrorPending";
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [PostgresFact]
    public async Task A_request_left_on_a_moved_songs_old_file_names_the_songs_file_after_migrating()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int moved, inPlace, unlinked, tooLong;
        await using (var db = database.NewContext())
        {
            var upgraded = Song("/store/new.flac");
            var untouched = Song("/store/kept.opus");
            var deep = Song("/" + new string('d', 3000) + "/new.flac");
            db.Songs.AddRange(upgraded, untouched, deep);
            await db.SaveChangesAsync();
            var requests = new[]
            {
                Request("/store/old.opus", upgraded.Id),
                Request("/store/kept.opus", untouched.Id),
                Request("/store/waiting.opus", null),
                Request("/store/deep.opus", deep.Id),
            };
            db.WishlistItems.AddRange(requests);
            await db.SaveChangesAsync();
            (moved, inPlace, unlinked, tooLong) = (requests[0].Id, requests[1].Id, requests[2].Id, requests[3].Id);

            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Before);
            await migrator.MigrateAsync();
        }

        await using var check = database.NewContext();
        var paths = await check.WishlistItems.IgnoreQueryFilters().ToDictionaryAsync(w => w.Id, w => w.DownloadedFilePath);
        Assert.Equal("/store/new.flac", paths[moved]);
        Assert.Equal("/store/kept.opus", paths[inPlace]);
        Assert.Equal("/store/waiting.opus", paths[unlinked]);
        Assert.Equal("/store/deep.opus", paths[tooLong]);
    }

    private static SongMetadata Song(string path) => new()
    {
        OwnerUserId = Owner,
        SourcePath = path,
        FileName = Path.GetFileName(path),
        Extension = Path.GetExtension(path),
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
    };

    private static WishlistItem Request(string path, int? songId) => new()
    {
        OwnerUserId = Owner,
        Title = "Song",
        Artist = "Artist",
        Status = WishlistItemStatus.Downloaded,
        DownloadedFilePath = path,
        DownloadedSongId = songId,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };
}
