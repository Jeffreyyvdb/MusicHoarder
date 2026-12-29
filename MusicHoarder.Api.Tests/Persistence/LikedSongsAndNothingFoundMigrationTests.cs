using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>The migrations of 26 December 2026, over rows from before them.</summary>
public sealed class LikedSongsAndNothingFoundMigrationTests
{
    private const string Before = "20261224211120_AddPlaylistSmartRules";
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [PostgresFact]
    public async Task Duplicate_liked_songs_become_one_and_songs_nobody_found_are_marked()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int kept, other, withSongs, empty;
        await using (var db = database.NewContext())
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync();
            var song = Song("1.flac", ProviderAttemptStatus.NoMatch);
            var failed = Song("2.flac", ProviderAttemptStatus.Failed);
            db.Songs.AddRange(song, failed);
            // Added before the way down, because the row has columns the older table does not.
            db.WishlistItems.AddRange(Item("a"), Item("b"), Item("c"), Item("d"));
            await db.SaveChangesAsync();
            await migrator.MigrateAsync(Before);

            var sources = new[] { Liked(), Liked(autoSync: true), Liked() };
            var archive = new WishlistSource
            {
                OwnerUserId = Owner, SourceType = WishlistSourceType.Playlist, SpotifyPlaylistId = "p", Name = "Mix", CreatedAtUtc = DateTime.UtcNow,
            };
            foreach (var source in sources.Append(archive))
            {
                db.WishlistSources.Add(source);
                await db.SaveChangesAsync();
            }
            (kept, other) = (sources[0].Id, archive.Id);

            var first = Playlist("first", sources[1].Id);
            var second = Playlist("second", sources[2].Id);
            db.Playlists.AddRange(first, second);
            foreach (var (title, sourceId) in new[] { ("a", sources[0].Id), ("b", sources[1].Id), ("c", sources[2].Id), ("d", archive.Id) })
                await db.WishlistItems.Where(i => i.Title == title).ExecuteUpdateAsync(u => u.SetProperty(i => i.WishlistSourceId, sourceId));
            db.ExportedPlaylists.AddRange(Export("Liked Songs.m3u8"), Export("Liked Songs (2).m3u8"));
            await db.SaveChangesAsync();
            // PlaylistEntries gained columns in later migrations, so insert the pre-migration row with the columns that existed at Before.
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO "PlaylistEntries" ("PlaylistId", "SongId", "Position", "AddedAtUtc")
                 VALUES ({second.Id}, {song.Id}, {0}, {DateTime.UtcNow})
                 """);
            (empty, withSongs) = (first.Id, second.Id);

            await migrator.MigrateAsync();
        }

        await using var check = database.NewContext();
        var sourcesLeft = await check.WishlistSources.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();
        Assert.Equal([kept, other], sourcesLeft.Select(s => s.Id));
        Assert.True(sourcesLeft[0].AutoSync);
        Assert.Equal(
            [kept, kept, kept, other],
            await check.WishlistItems.IgnoreQueryFilters().OrderBy(i => i.Title).Select(i => i.WishlistSourceId!.Value).ToListAsync());
        var playlists = await check.Playlists.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, p => p.WishlistSourceId);
        Assert.Equal(kept, playlists[empty]);
        Assert.Null(playlists[withSongs]);
        Assert.Single(await check.ExportedPlaylists.IgnoreQueryFilters().ToListAsync());

        Assert.Equal(
            [true, false],
            await check.Songs.IgnoreQueryFilters().OrderBy(s => s.FileName).Select(s => s.EveryProviderFoundNothing).ToListAsync());

        check.ExportedPlaylists.Add(Export("again.m3u8"));
        await Assert.ThrowsAsync<DbUpdateException>(() => check.SaveChangesAsync());
    }

    private static SongMetadata Song(string file, ProviderAttemptStatus answer) => new()
    {
        OwnerUserId = Owner, SourcePath = "/music/" + file, FileName = file, Extension = ".flac", FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow, IndexedAtUtc = DateTime.UtcNow, EnrichmentStatus = EnrichmentStatus.NeedsReview,
        ProviderAttempts = [new SongProviderAttempt { Provider = EnrichmentProvider.Deezer, Status = answer, AttemptedAtUtc = DateTime.UtcNow }],
    };

    private static WishlistSource Liked(bool autoSync = false) => new()
    {
        OwnerUserId = Owner, SourceType = WishlistSourceType.LikedSongs, Name = "Liked Songs", AutoSync = autoSync, CreatedAtUtc = DateTime.UtcNow,
    };

    private static Playlist Playlist(string name, int sourceId) => new()
    {
        OwnerUserId = Owner, Name = name, WishlistSourceId = sourceId, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
    };

    private static WishlistItem Item(string title) => new()
    {
        OwnerUserId = Owner, Title = title, Artist = "Artist", SpotifyTrackId = title,
        CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
    };

    private static ExportedPlaylist Export(string file) => new()
    {
        OwnerUserId = Owner, Kind = ExportedPlaylistKind.LikedSongs, Name = "Liked Songs", FilePath = "/library/Playlists/" + file, UpdatedAtUtc = DateTime.UtcNow,
    };
}
