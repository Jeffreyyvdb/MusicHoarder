using System.IO.Abstractions;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Assets;

/// <summary>
/// The Unused files listing and deletion. The listing is SQL and the deletion races every linker, so all of
/// it runs on Postgres and real files.
/// </summary>
public sealed class UnusedFilesTests : IAsyncLifetime
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly DateTime Long = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-unused-{Guid.NewGuid():N}");
    private PostgresTestDatabase _database = null!;

    private string Source => Path.Combine(_root, "source");
    private string Downloads => Path.Combine(_root, "downloads");
    private string Destination => Path.Combine(_root, "dest");

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.ServerConnectionString))
            return;
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Downloads);
        Directory.CreateDirectory(Destination);
        _database = await PostgresTestDatabase.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [PostgresFact]
    public async Task Lists_only_the_files_no_live_row_or_pending_download_uses()
    {
        await using var db = _database.NewContext();
        var played = Long.AddDays(30);

        var bySource = Asset(db, Stored("by-source"));
        Song(db, bySource.StoragePath);
        var byLink = Asset(db, Stored("by-link"));
        Song(db, Elsewhere("by-link")).AudioAsset = byLink;
        var byCopy = Asset(db, Stored("by-destination"));
        Song(db, Elsewhere("by-destination")).DestinationPath = byCopy.StoragePath;
        var released = Asset(db, Stored("released"));
        var releasedSong = Song(db, Elsewhere("released"));
        releasedSong.PreviousDestinationPath = released.StoragePath;
        releasedSong.SourceReleasedAtUtc = Long;

        var downloading = Asset(db, Stored("downloading"));
        Item(db, "a", WishlistItemStatus.Downloading, downloading.StoragePath);
        var awaitingScan = Asset(db, Stored("awaiting-scan"));
        Item(db, "b", WishlistItemStatus.Downloaded, awaitingScan.StoragePath);
        var upgrade = Asset(db, Stored("upgrade"));
        var upgraded = Song(db, Elsewhere("upgraded"));
        var request = new UpgradeRequest { Song = upgraded, OwnerUserId = Owner, CreatedAtUtc = Long, UpdatedAtUtc = Long };
        request.MarkAwaitingIngest(upgrade.StoragePath);
        db.UpgradeRequests.Add(request);

        // Registered in the download folder, with the content-store copy a second account plays.
        var copied = Asset(db, Path.Combine(Downloads, "copied.flac"));
        Song(db, Registry().ContentPath(copied.Sha256, copied.Container));

        var sharedAsset = Asset(db, Stored("shared"));
        Song(db, sharedAsset.StoragePath, deleted: true).AudioAsset = sharedAsset;
        Song(db, Elsewhere("shared-live")).AudioAsset = sharedAsset;

        Asset(db, Path.Combine(Source, "mine.flac"));
        Asset(db, Path.Combine(Destination, "library.flac"));
        Asset(db, Stored("purged")).PurgedAtUtc = Long;

        var removed = Asset(db, Stored("removed", length: 30));
        var removedSong = Song(db, removed.StoragePath, deleted: true);
        removedSong.Title = "Gone";
        removedSong.LastPlayedAtUtc = played;
        var orphan = Asset(db, Stored("orphan", length: 20));
        await db.SaveChangesAsync();

        var page = await Unused(db).ListAsync(UnusedFileSort.Size, descending: true, 0, 10, default);

        Assert.Equal([removed.Id, orphan.Id], page.Files.Select(f => f.Id));
        Assert.Equal(2, page.Total);
        Assert.Equal(50, page.TotalBytes);
        var first = page.Files[0];
        Assert.Equal(("Gone", "Artist", 30L, played), (first.Title, first.Artist, first.SizeBytes, first.LastUsedAtUtc));
        Assert.False(string.IsNullOrEmpty(first.LastOwner));
        Assert.Null(page.Files[1].LastOwner);
        Assert.Equal(Long, page.Files[1].LastUsedAtUtc);

        var second = await Unused(db).ListAsync(UnusedFileSort.LastUsed, descending: true, 1, 1, default);
        Assert.Equal(orphan.Id, Assert.Single(second.Files).Id);
        Assert.Equal(2, second.Total);
    }

    [PostgresFact]
    public async Task A_deleted_files_row_stays_marked_and_the_same_bytes_revive_it()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("song"));
        await db.SaveChangesAsync();
        var path = asset.StoragePath;
        var bytes = await File.ReadAllBytesAsync(path);

        var result = await Unused(db).DeleteAsync([Audio(asset)], default);

        Assert.Equal(new UnusedFileDeletion(1, bytes.Length, 0, 0), result);
        Assert.False(File.Exists(path));
        Assert.NotNull((await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);

        var staged = Path.Combine(Downloads, "again.flac");
        await File.WriteAllBytesAsync(staged, bytes);
        var registry = Registry();
        var (stored, revived, _) = await registry.StoreDownloadAsync(db, (await registry.ReadAsync(staged, default))!, default);
        await db.SaveChangesAsync();
        DownloadPublication.Publish(stored);

        Assert.Equal(asset.Id, revived.Id);
        Assert.Null((await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);
        Assert.True(File.Exists(stored));
    }

    [PostgresFact]
    public async Task A_file_a_song_started_to_use_since_the_listing_is_kept()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("song"));
        await db.SaveChangesAsync();
        Assert.Single((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);

        Task<UnusedFileDeletion> deletion;
        using (await AudioAssetRegistry.ClaimAsync(default))
        {
            deletion = Task.Run(async () =>
            {
                await using var context = _database.NewContext();
                return await Unused(context).DeleteAsync([Audio(asset)], default);
            });
            // The linker holds the claim: the deletion cannot have looked yet.
            await Task.Delay(200);
            Assert.False(deletion.IsCompleted);
            Song(db, asset.StoragePath).AudioAsset = asset;
            await db.SaveChangesAsync();
        }

        Assert.Equal(new UnusedFileDeletion(0, 0, 1, 0), await deletion);
        Assert.True(File.Exists(asset.StoragePath));
        Assert.Null((await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);
    }

    [PostgresFact]
    public async Task A_delete_that_fails_changes_nothing()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;
        await using var db = _database.NewContext();
        var path = Path.Combine(Downloads, "locked", "song.flac");
        var asset = Asset(db, path);
        AudioAssetRegistry.MarkLeft(asset, path, returnsOnPurge: true);
        await db.SaveChangesAsync();
        var folder = Path.GetDirectoryName(path)!;

        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal(new UnusedFileDeletion(0, 0, 0, 1), await Unused(db).DeleteAsync([Audio(asset)], default));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var kept = await db.AudioAssets.AsNoTracking().SingleAsync();
        Assert.Null(kept.PurgedAtUtc);
        Assert.Equal([asset.StoragePath], kept.LeftPaths);
        Assert.Equal([asset.StoragePath], kept.OwnerLeftPaths);
    }

    [PostgresFact]
    public async Task A_file_outside_the_managed_folders_is_never_deleted()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Path.Combine(Source, "mine.flac"));
        await db.SaveChangesAsync();

        Assert.Equal(new UnusedFileDeletion(0, 0, 0, 1), await Unused(db).DeleteAsync([Audio(asset)], default));
        Assert.True(File.Exists(asset.StoragePath));
    }

    [PostgresFact]
    public async Task A_removed_songs_video_is_listed_and_purged_and_a_live_songs_is_not()
    {
        await using var db = _database.NewContext();
        var dead = Video(db, Song(db, Elsewhere("dead"), deleted: true), "dead", length: 40);
        var live = Video(db, Song(db, Elsewhere("live")), "live", length: 40);
        var thumbnail = Path.ChangeExtension(dead.FilePath!, ".jpg");
        await File.WriteAllBytesAsync(thumbnail, new byte[2]);
        await db.SaveChangesAsync();
        var path = dead.FilePath!;

        var listed = Assert.Single((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);
        Assert.Equal((UnusedFileKind.Video, dead.Id, 40L), (listed.Kind, listed.Id, listed.SizeBytes));

        var result = await Unused(db).DeleteAsync(
            [new(UnusedFileKind.Video, dead.Id), new(UnusedFileKind.Video, live.Id)], default);

        Assert.Equal(new UnusedFileDeletion(1, 42, 1, 0), result);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(thumbnail));
        Assert.True(File.Exists(live.FilePath));
        var row = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking().SingleAsync(v => v.Id == dead.Id);
        Assert.NotNull(row.PurgedAtUtc);
        Assert.Null(row.FilePath);
        Assert.Empty((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);

        // A purged row does not stand in the way of a new pick for the song.
        var picked = await MusicVideoFetchQueue.TryPickAsync(db, new MusicVideoChannel(), row.SongId, "abc", default);
        Assert.Equal((dead.Id, (DateTime?)null, MusicVideoStatus.Fetching), (picked!.Id, picked.PurgedAtUtc, picked.Status));
    }

    private static UnusedFileRef Audio(AudioAsset asset) => new(UnusedFileKind.Audio, asset.Id);

    private IOptions<MusicEnricherOptions> Options() => Microsoft.Extensions.Options.Options.Create(
        new MusicEnricherOptions
        {
            SourceDirectory = Source,
            DestinationDirectory = Destination,
            DownloadDirectory = Downloads,
            StorageMode = StorageMode.Hosted,
        });

    private AudioAssetRegistry Registry() => new(Options(), TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance);

    private UnusedFiles Unused(MusicHoarderDbContext db) => new(
        db, Registry(), new FileSystem(), Options(), new MutableOptionsMonitor<SyncOptions>(new SyncOptions()),
        TimeProvider.System, NullLogger<UnusedFiles>.Instance);

    private string Stored(string name, int length = 10)
    {
        var bytes = new byte[length];
        System.Text.Encoding.UTF8.GetBytes(name).AsSpan(0, Math.Min(length, name.Length)).CopyTo(bytes);
        var path = Registry().ContentPath(Convert.ToHexStringLower(SHA256.HashData(bytes)), "flac");
        Write(path, bytes);
        return path;
    }

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private string Elsewhere(string name) => Path.Combine(_root, "elsewhere", $"{name}.flac");

    private static AudioAsset Asset(MusicHoarderDbContext db, string path)
    {
        if (!File.Exists(path))
            Write(path, System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(path)));
        var bytes = File.ReadAllBytes(path);
        var asset = new AudioAsset
        {
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            StoragePath = path,
            SizeBytes = bytes.Length,
            Container = "flac",
            CreatedAtUtc = Long,
            LastReferencedAtUtc = Long,
        };
        db.AudioAssets.Add(asset);
        return asset;
    }

    private static SongMetadata Song(MusicHoarderDbContext db, string path, bool deleted = false)
    {
        var song = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".flac",
            FileSizeBytes = 1,
            LastModifiedUtc = Long,
            IndexedAtUtc = Long,
            Title = "Title",
            Artist = "Artist",
        };
        if (deleted)
            song.SoftDelete();
        db.Songs.Add(song);
        return song;
    }

    private SongMusicVideo Video(MusicHoarderDbContext db, SongMetadata song, string name, int length)
    {
        var path = Path.Combine(Downloads, "videos", $"{name}.mp4");
        Write(path, new byte[length]);
        var video = new SongMusicVideo { Song = song, FilePath = path, Status = MusicVideoStatus.Ready, FetchedAtUtc = Long };
        db.SongMusicVideos.Add(video);
        return video;
    }

    private static void Item(MusicHoarderDbContext db, string key, WishlistItemStatus status, string path) =>
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            SpotifyTrackId = key,
            Title = "Title",
            Artist = "Artist",
            Status = status,
            DownloadedFilePath = path,
            UpdatedAtUtc = Long,
        });
}
