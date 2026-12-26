using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Endpoints;

public class LibraryFoldersEndpointsTests
{
    private const string DestRoot = "/srv/music/library";

    [Fact]
    public void BuildFolderTree_RollsUpCountsDurationAndLatestAddedWithoutHostPrefixes()
    {
        var t1 = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 3, 15, 18, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 2, 20, 8, 0, 0, DateTimeKind.Utc);

        var rows = new[]
        {
            new LibraryFoldersEndpoints.FolderTreeSongRow($"{DestRoot}/Mixtapes/2024 Sets/Club Edits/01.flac", 240, t1),
            new LibraryFoldersEndpoints.FolderTreeSongRow($"{DestRoot}/Mixtapes/2024 Sets/02.flac", 180, t2),
            new LibraryFoldersEndpoints.FolderTreeSongRow($"{DestRoot}/loose.mp3", 120, t3),
            // Outside configured destination root: must be ignored so host prefixes never leak.
            new LibraryFoldersEndpoints.FolderTreeSongRow("/other/host/path/secret.flac", 300, t2),
        };

        var root = LibraryFoldersEndpoints.BuildFolderTree(rows, [DestRoot]).ToDto();

        Assert.Equal("All folders", root.Name);
        Assert.Equal(string.Empty, root.Path);
        Assert.Equal(3, root.TrackCount);
        Assert.Equal(1, root.DirectTrackCount);
        Assert.Equal(1, root.SubfolderCount);
        Assert.Equal(540, root.TotalDurationSeconds);
        Assert.Equal(t2, root.LatestAddedAtUtc);

        var mixtapes = Assert.Single(root.Children);
        Assert.Equal("Mixtapes", mixtapes.Name);
        Assert.Equal("Mixtapes", mixtapes.Path);
        Assert.Equal(2, mixtapes.TrackCount);
        Assert.Equal(0, mixtapes.DirectTrackCount);
        Assert.Equal(1, mixtapes.SubfolderCount);
        Assert.Equal(420, mixtapes.TotalDurationSeconds);

        var sets = Assert.Single(mixtapes.Children);
        Assert.Equal("2024 Sets", sets.Name);
        Assert.Equal("Mixtapes/2024 Sets", sets.Path);
        Assert.Equal(2, sets.TrackCount);
        Assert.Equal(1, sets.DirectTrackCount);
        Assert.Equal(1, sets.SubfolderCount);

        var club = Assert.Single(sets.Children);
        Assert.Equal("Club Edits", club.Name);
        Assert.Equal("Mixtapes/2024 Sets/Club Edits", club.Path);
        Assert.Equal(1, club.TrackCount);
        Assert.Equal(1, club.DirectTrackCount);
        Assert.Equal(0, club.SubfolderCount);

        var serialized = JsonSerializer.Serialize(root);
        Assert.DoesNotContain("/srv/music", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("other/host", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StandardMember_CanBrowseFoldersAndTracksForOwnAndSharedSongsWithout403OrHostPaths()
    {
        var dbOptions = NewDbOptions();
        await SeedSongs(dbOptions,
            Song(1, TestUsers.OwnerId, "DJ Koze", "2024 Sets", "Midnight Groove",
                $"{DestRoot}/Mixtapes/2024 Sets/01.flac", "/host/raw-source/secret1.flac", 258, trackNumber: 1),
            Song(2, TestUsers.OwnerId, "Four Tet", "2024 Sets", "Horizon Dub",
                $"{DestRoot}/Mixtapes/2024 Sets/Club Edits/02.flac", "/host/raw-source/secret2.flac", 302, trackNumber: 2),
            // Unshared song from owner — must not appear to the member.
            Song(3, TestUsers.OwnerId, "Private Artist", "Private Album", "Unshared Track",
                $"{DestRoot}/Private/03.flac", "/host/raw-source/secret3.flac", 200, trackNumber: 1),
            // Member's own built song — must appear.
            Song(4, TestUsers.FriendId, "Caribou", "Own Mix", "Sunset Loop",
                $"{DestRoot}/My Mixes/01.flac", "/host/raw-source/member-own.flac", 234, trackNumber: 1),
            // Deleted song — must not appear.
            Song(5, TestUsers.FriendId, "Deleted", "Deleted", "Gone",
                $"{DestRoot}/Deleted/01.flac", "/host/raw-source/deleted.flac", 100, deleted: true));

        await GrantAlbum(dbOptions, TestUsers.OwnerId, TestUsers.FriendId, "dj koze", "2024 sets");
        await GrantAlbum(dbOptions, TestUsers.OwnerId, TestUsers.FriendId, "four tet", "2024 sets");

        var member = new CurrentUser(TestUsers.FriendId, "friend@example.com", UserRole.Member, "Friend");
        var enricherOptions = new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
        {
            SourceDirectory = "/host/raw-source",
            DestinationDirectory = DestRoot,
        });

        await using var db = new MusicHoarderDbContext(dbOptions, new TestCurrentUserAccessor(member));
        var scopeResolver = new LibraryScopeResolver(new TestCurrentUserAccessor(member), new SharedLibraryGrantResolver());

        // 1. Folder tree
        var treeResult = await LibraryFoldersEndpoints.GetLibraryFolders(
            db, scopeResolver, enricherOptions, new TestCurrentUserAccessor(member), CancellationToken.None);
        var treeOk = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<LibraryFoldersEndpoints.LibraryFolderNodeDto>>(treeResult);
        var tree = treeOk.Value!;

        Assert.Equal(3, tree.TrackCount);
        Assert.Equal(["Mixtapes", "My Mixes"], tree.Children.Select(c => c.Name).ToArray());
        Assert.DoesNotContain(tree.Children, c => c.Name is "Private" or "Deleted");

        var treeJson = JsonSerializer.Serialize(tree);
        Assert.DoesNotContain(DestRoot, treeJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/host/raw-source", treeJson, StringComparison.OrdinalIgnoreCase);

        // 2. Immediate tracks in Mixtapes/2024 Sets
        var directResult = await LibraryFoldersEndpoints.GetLibraryFolderTracks(
            "Mixtapes/2024 Sets", false, db, scopeResolver, enricherOptions, new TestCurrentUserAccessor(member), CancellationToken.None);
        var directOk = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<LibraryFoldersEndpoints.LibraryFolderTracksResponse>>(directResult);
        var direct = directOk.Value!;

        Assert.Equal("Mixtapes/2024 Sets", direct.Path);
        Assert.False(direct.Recursive);
        var directTrack = Assert.Single(direct.Tracks);
        Assert.Equal(1, directTrack.Id);
        Assert.Equal("Midnight Groove", directTrack.Title);
        Assert.Equal("DJ Koze", directTrack.Artist);
        Assert.NotNull(directTrack.CoverUrl);
        Assert.StartsWith("/songs/1/cover?v=", directTrack.CoverUrl);

        var tracksJson = JsonSerializer.Serialize(direct);
        Assert.DoesNotContain(DestRoot, tracksJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/host/raw-source", tracksJson, StringComparison.OrdinalIgnoreCase);

        // 3. Recursive tracks in Mixtapes/2024 Sets
        var recursiveResult = await LibraryFoldersEndpoints.GetLibraryFolderTracks(
            "Mixtapes/2024 Sets", true, db, scopeResolver, enricherOptions, new TestCurrentUserAccessor(member), CancellationToken.None);
        var recursiveOk = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<LibraryFoldersEndpoints.LibraryFolderTracksResponse>>(recursiveResult);
        var recursive = recursiveOk.Value!;

        Assert.True(recursive.Recursive);
        Assert.Equal([1, 2], recursive.Tracks.Select(t => t.Id).ToArray());
        Assert.Equal(560, recursive.TotalDurationSeconds);
    }

    [Fact]
    public async Task StandardMember_RouteHarnessAdmitsFolderEndpointsWithout403()
    {
        var dbOptions = NewDbOptions();
        var member = new CurrentUser(TestUsers.FriendId, "friend@example.com", UserRole.Member, "Friend");

        var outcome = await RouteHarness.SendAsync(member, "GET", "/api/library/folders", services =>
        {
            services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<MusicEnricherOptions>>(new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/host/raw-source",
                DestinationDirectory = DestRoot,
            }));
            services.AddScoped<ISharedLibraryGrantResolver, SharedLibraryGrantResolver>();
            services.AddScoped<ILibraryScopeResolver, LibraryScopeResolver>();
            services.AddScoped(sp => new MusicHoarderDbContext(dbOptions, sp.GetRequiredService<ICurrentUserAccessor>()));
        });

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        Assert.False(outcome.Refused);
    }

    [Fact]
    public async Task GetLibraryFolderTracks_RejectsParentTraversalPath()
    {
        var dbOptions = NewDbOptions();
        var member = new CurrentUser(TestUsers.FriendId, "friend@example.com", UserRole.Member, "Friend");
        var enricherOptions = new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions { DestinationDirectory = DestRoot });

        await using var db = new MusicHoarderDbContext(dbOptions, new TestCurrentUserAccessor(member));
        var scopeResolver = new LibraryScopeResolver(new TestCurrentUserAccessor(member), new SharedLibraryGrantResolver());

        var result = await LibraryFoldersEndpoints.GetLibraryFolderTracks(
            "../etc", false, db, scopeResolver, enricherOptions, new TestCurrentUserAccessor(member), CancellationToken.None);

        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, statusResult.StatusCode);
    }

    private static DbContextOptions<MusicHoarderDbContext> NewDbOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

    private static async Task SeedSongs(DbContextOptions<MusicHoarderDbContext> options, params SongMetadata[] songs)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
    }

    private static async Task GrantAlbum(
        DbContextOptions<MusicHoarderDbContext> options,
        Guid ownerId,
        Guid granteeId,
        string artistKey,
        string albumKey)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.LibraryShareGrants.Add(new LibraryShareGrant
        {
            OwnerUserId = ownerId,
            GranteeUserId = granteeId,
            Scope = ShareGrantScope.Album,
            ArtistKey = artistKey,
            AlbumKey = albumKey,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static SongMetadata Song(
        int id,
        Guid ownerId,
        string artist,
        string album,
        string title,
        string destinationPath,
        string sourcePath,
        int durationSeconds,
        int? trackNumber = null,
        bool deleted = false) =>
        new()
        {
            Id = id,
            OwnerUserId = ownerId,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            Title = title,
            FileName = Path.GetFileName(destinationPath),
            Extension = Path.GetExtension(destinationPath),
            FileSizeBytes = 1024,
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            DurationSeconds = durationSeconds,
            TrackNumber = trackNumber,
            HasCoverArt = true,
            EnrichmentStatus = EnrichmentStatus.Matched,
            LibraryBuildStatus = LibraryBuildStatus.Done,
            IndexedAtUtc = DateTime.UtcNow,
            LibraryBuiltAtUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null,
        };
}
