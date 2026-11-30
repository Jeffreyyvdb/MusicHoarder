using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Assets;

public sealed class LibraryManifestTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-manifest-{Guid.NewGuid():N}");
    private readonly string _databaseName = Guid.NewGuid().ToString("N");

    private string Destination => Path.Combine(_root, "dest").Replace('\\', '/');
    private string Downloads => Path.Combine(_root, "downloads").Replace('\\', '/');
    private string Store => $"{Downloads}/content";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Built_songs_map_to_their_library_copy_or_stored_file_and_nothing_else_is_listed()
    {
        await using (var db = NewContext())
        {
            Song(db, "/music/a.flac", "Artist A", "Album A", "One", 1, s => s.DestinationPath = $"{Destination}/Artist A/Album A/01 - One.flac");
            Song(db, $"{Store}/ab/cd/abcd.opus", "Artist B", "Album B", "Two", 2,
                s => s.AudioAsset = Asset('1', $"{Store}/ab/cd/abcd.opus"));
            Song(db, "/music/in-place.mp3", "Artist C", "Album C", "Three", 3,
                s => s.AudioAsset = Asset('2', "/music/in-place.mp3"));
            Song(db, $"{Store}/ef/gh/efgh.opus", "Artist D", "Album D", "Gone", 4,
                s => { s.AudioAsset = Asset('3', $"{Store}/ef/gh/efgh.opus"); s.DeletedAtUtc = DateTime.UtcNow; });
            Song(db, $"{Store}/ij/kl/ijkl.opus", "Artist E", "Album E", "Pending", 5,
                s => { s.AudioAsset = Asset('4', $"{Store}/ij/kl/ijkl.opus"); s.LibraryBuildStatus = LibraryBuildStatus.Pending; });
            await db.SaveChangesAsync();
        }

        await using var read = NewContext();
        var entries = await Writer(read).BuildAsync(default);

        Assert.Equal(2, entries.Count);
        var library = Assert.Single(entries, e => e.Source == LibraryManifestSource.Library);
        Assert.Equal("Artist A/Album A/01 - One.flac", library.OrganizedPath);
        Assert.Equal("Artist A/Album A/01 - One.flac", library.SourcePath);
        var content = Assert.Single(entries, e => e.Source == LibraryManifestSource.Content);
        Assert.Equal("ab/cd/abcd.opus", content.SourcePath);
        Assert.StartsWith("Artist B/", content.OrganizedPath);
        Assert.EndsWith(".opus", content.OrganizedPath);
        Assert.Contains("Two", content.OrganizedPath);
    }

    [Fact]
    public async Task Two_songs_with_one_organized_path_both_stay_listed()
    {
        await using (var db = NewContext())
        {
            Song(db, $"{Store}/aa/aa/aaaa.opus", "Artist", "Album", "Same", 1, s => s.AudioAsset = Asset('5', $"{Store}/aa/aa/aaaa.opus"));
            Song(db, $"{Store}/bb/bb/bbbb.opus", "Artist", "Album", "Same", 1, s => s.AudioAsset = Asset('6', $"{Store}/bb/bb/bbbb.opus"));
            await db.SaveChangesAsync();
        }

        await using var read = NewContext();
        var entries = await Writer(read).BuildAsync(default);

        Assert.Equal(2, entries.Select(e => e.OrganizedPath).Distinct().Count());
        Assert.Contains(entries, e => e.OrganizedPath.Contains(" ["));
    }

    [Fact]
    public async Task Paths_that_differ_only_in_case_or_already_carry_an_id_stay_distinct_and_dotted_titles_keep_their_name()
    {
        await using (var db = NewContext())
        {
            Song(db, $"{Store}/aa/aa/aaaa.opus", "Artist", "Album", "Mr. Brightside", 1, s => s.AudioAsset = Asset('a', $"{Store}/aa/aa/aaaa.opus"));
            Song(db, $"{Store}/bb/bb/bbbb.opus", "Artist", "Album", "mr. brightside", 1, s => s.AudioAsset = Asset('b', $"{Store}/bb/bb/bbbb.opus"));
            Song(db, $"{Store}/cc/cc/cccc.opus", "Artist", "Album", "Mr. Brightside", 1, s => s.AudioAsset = Asset('c', $"{Store}/cc/cc/cccc.opus"));
            await db.SaveChangesAsync();
        }

        await using var read = NewContext();
        var paths = (await Writer(read).BuildAsync(default)).Select(e => e.OrganizedPath).ToList();

        Assert.Equal(3, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(paths, p => Assert.EndsWith(".opus", p));
        Assert.All(paths, p => Assert.Contains("Brightside", p, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Hosted_tracks_of_one_album_share_the_folder_the_build_would_elect()
    {
        await using (var db = NewContext())
        {
            Song(db, $"{Store}/aa/aa/aaaa.opus", "Artist", "Album", "One", 1, s => { s.AudioAsset = Asset('d', $"{Store}/aa/aa/aaaa.opus"); s.Year = 2020; });
            Song(db, $"{Store}/bb/bb/bbbb.opus", "Artist", "Album", "Two", 2, s => { s.AudioAsset = Asset('e', $"{Store}/bb/bb/bbbb.opus"); s.Year = 2020; });
            Song(db, $"{Store}/cc/cc/cccc.opus", "Artist", "Album", "Three", 3, s => { s.AudioAsset = Asset('f', $"{Store}/cc/cc/cccc.opus"); s.Year = 2021; });
            await db.SaveChangesAsync();
        }

        await using var read = NewContext();
        var folders = (await Writer(read).BuildAsync(default)).Select(e => Path.GetDirectoryName(e.OrganizedPath)).Distinct().ToList();

        Assert.Single(folders);
    }

    [Fact]
    public async Task The_manifest_is_written_into_the_content_store_once_until_it_changes()
    {
        await using (var db = NewContext())
        {
            Song(db, $"{Store}/ab/cd/abcd.opus", "Artist", "Album", "Song", 1, s => s.AudioAsset = Asset('7', $"{Store}/ab/cd/abcd.opus"));
            await db.SaveChangesAsync();
        }

        await using var read = NewContext();
        var writer = Writer(read);
        Assert.True(await writer.WriteAsync(default));
        Assert.False(await writer.WriteAsync(default));

        var lines = await File.ReadAllLinesAsync(Path.Combine(Store, LibraryManifestWriter.Folder, LibraryManifestWriter.FileName));
        Assert.Equal(LibraryManifestWriter.Header, lines[0]);
        var fields = lines[1].Split('\t');
        Assert.Equal(["content", "ab/cd/abcd.opus"], fields[1..]);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Store, LibraryManifestWriter.Folder), "*.tmp", SearchOption.AllDirectories));
    }

    private LibraryManifestWriter Writer(MusicHoarderDbContext db)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/music",
            DestinationDirectory = Destination,
            DownloadDirectory = Downloads,
            StorageMode = StorageMode.Hosted,
        });
        return new LibraryManifestWriter(
            db, new DestinationPathResolver(options), new AlbumIdentityReconciler(), new OwnerLookupService(), options,
            NullLogger<LibraryManifestWriter>.Instance);
    }

    private MusicHoarderDbContext NewContext()
        => new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(_databaseName).Options);

    private static AudioAsset Asset(char hash, string path) => new()
    {
        Sha256 = new string(hash, 64),
        StoragePath = path,
        SizeBytes = 1,
        Container = Path.GetExtension(path).TrimStart('.'),
    };

    private static void Song(
        MusicHoarderDbContext db, string path, string artist, string album, string title, int track, Action<SongMetadata> configure)
    {
        var song = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = Path.GetExtension(path),
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            Title = title,
            TrackNumber = track,
            EnrichmentStatus = EnrichmentStatus.Matched,
            LibraryBuildStatus = LibraryBuildStatus.Done,
        };
        configure(song);
        db.Songs.Add(song);
    }
}
