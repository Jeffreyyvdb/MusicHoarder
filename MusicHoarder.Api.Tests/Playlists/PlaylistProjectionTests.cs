using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Playlists;

/// <summary>
/// <see cref="PlaylistProjection"/> on its own: the load that gives every collected source its playlist
/// row, and the DTO build, which must answer the same whether the listing handed it the sources it
/// already read or it reads them itself. The routes' behaviour is pinned in <c>PlaylistsEndpointsTests</c>.
/// </summary>
public class PlaylistProjectionTests
{
    [Fact]
    public async Task Load_returns_the_rows_it_created_and_creates_none_the_second_time()
    {
        var options = NewOptions();
        int likedId, roadId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var liked = Source(WishlistSourceType.LikedSongs, "Liked Songs");
            var road = Source(WishlistSourceType.Playlist, "Road trip");
            seed.WishlistSources.AddRange(liked, road);
            seed.Playlists.Add(new Playlist
            {
                OwnerUserId = TestUsers.OwnerId,
                Name = "Made here",
                ExportToLibrary = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
                Entries = { new PlaylistEntry { SongId = 7, Position = 0, AddedAtUtc = DateTime.UtcNow } },
            });
            await seed.SaveChangesAsync();
            likedId = liked.Id;
            roadId = road.Id;
        }

        await using var db = Context(options);
        var (playlists, sources) = await PlaylistProjection.LoadWithSourcePlaylistsAsync(db, TestUsers.OwnerId, default);

        Assert.Equal([likedId, roadId], sources.Keys.Order());
        Assert.Equal(3, playlists.Count);
        Assert.Equal([likedId, roadId], playlists.Where(p => p.WishlistSourceId != null).Select(p => p.WishlistSourceId!.Value).Order());
        // The rows come with their entries, which the build reads.
        Assert.Equal([7], playlists.Single(p => p.Name == "Made here").Entries.Select(e => e.SongId));

        var (again, _) = await PlaylistProjection.LoadWithSourcePlaylistsAsync(db, TestUsers.OwnerId, default);
        Assert.Equal(playlists.Select(p => p.Id).Order(), again.Select(p => p.Id).Order());
        Assert.Equal(3, await db.Playlists.CountAsync());
    }

    [Fact]
    public async Task Build_answers_the_same_with_preloaded_sources_as_with_its_own_read()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.WishlistSources.AddRange(
                Source(WishlistSourceType.YouTubePlaylist, "Cool music", youTubePlaylistId: "PL1"),
                Source(WishlistSourceType.DeezerPlaylist, "Another source"));
            seed.Songs.Add(Song(7));
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options);
        var (playlists, sources) = await PlaylistProjection.LoadWithSourcePlaylistsAsync(db, TestUsers.OwnerId, default);
        var coolId = playlists.Single(p => p.Name == "Cool music").Id;
        db.PlaylistEntries.Add(new PlaylistEntry { PlaylistId = coolId, SongId = 7, Position = 0, AddedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var one = await db.Playlists.AsNoTracking().Include(p => p.Entries).Where(p => p.Id == coolId).ToListAsync();

        var preloaded = await PlaylistProjection.BuildAsync(db, TestLibraryScope.For(TestCurrentUserAccessor.OwnerUser), one, default, sources);
        var ownRead = await PlaylistProjection.BuildAsync(db, TestLibraryScope.For(TestCurrentUserAccessor.OwnerUser), one, default);

        var dto = Assert.Single(preloaded);
        Assert.Equal(dto, Assert.Single(ownRead), new PlaylistDtoComparer());
        Assert.Equal("youtube", dto.Source!.Type);
        Assert.Equal("https://www.youtube.com/playlist?list=PL1", dto.Source.Url);
        Assert.Equal([7], dto.SongIds);
        Assert.Equal([7], dto.AddedSongIds);
    }

    [Fact]
    public async Task Build_projects_description_and_versioned_cover_url_for_native_playlists()
    {
        var options = NewOptions();
        var updatedAt = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        int withCoverId, withoutCoverId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var withCover = new Playlist
            {
                OwnerUserId = TestUsers.OwnerId,
                Name = "Late Night",
                Description = "Synthwave for long drives",
                CoverImagePath = "/data/playlist-covers/playlist-1.jpg",
                CoverContentType = "image/jpeg",
                CoverUpdatedAtUtc = updatedAt,
                CreatedAtUtc = updatedAt,
                UpdatedAtUtc = updatedAt,
            };
            var withoutCover = new Playlist
            {
                OwnerUserId = TestUsers.OwnerId,
                Name = "Plain",
                CreatedAtUtc = updatedAt,
                UpdatedAtUtc = updatedAt,
            };
            seed.Playlists.AddRange(withCover, withoutCover);
            await seed.SaveChangesAsync();
            withCoverId = withCover.Id;
            withoutCoverId = withoutCover.Id;
        }

        await using var db = Context(options);
        var rows = await db.Playlists.AsNoTracking().Include(p => p.Entries).ToListAsync();
        var dtos = await PlaylistProjection.BuildAsync(db, TestLibraryScope.For(TestCurrentUserAccessor.OwnerUser), rows, default);

        var withCoverDto = dtos.Single(p => p.Id == withCoverId);
        Assert.Equal("Synthwave for long drives", withCoverDto.Description);
        Assert.Equal($"/api/playlists/{withCoverId}/cover?v={updatedAt.Ticks}", withCoverDto.CoverUrl);

        var withoutCoverDto = dtos.Single(p => p.Id == withoutCoverId);
        Assert.Null(withoutCoverDto.Description);
        Assert.Null(withoutCoverDto.CoverUrl);
    }

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static MusicHoarderDbContext Context(DbContextOptions<MusicHoarderDbContext> options) =>
        new(options, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser));

    private static WishlistSource Source(WishlistSourceType type, string name, string? youTubePlaylistId = null) => new()
    {
        OwnerUserId = TestUsers.OwnerId,
        SourceType = type,
        YouTubePlaylistId = youTubePlaylistId,
        Name = name,
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static SongMetadata Song(int id) => new()
    {
        Id = id,
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = $"/music/{id}.mp3",
        FileName = $"{id}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        Artist = "Artist",
        AlbumArtist = "Artist",
        Album = "Album",
        Title = $"Song {id}",
        LibraryBuildStatus = LibraryBuildStatus.Done,
        DestinationPath = $"/dest/{id}.mp3",
        LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    /// <summary>Records hold lists by reference; compare what they carry.</summary>
    private sealed class PlaylistDtoComparer : IEqualityComparer<Api.Endpoints.PlaylistsEndpoints.PlaylistDto>
    {
        public bool Equals(Api.Endpoints.PlaylistsEndpoints.PlaylistDto? x, Api.Endpoints.PlaylistsEndpoints.PlaylistDto? y) =>
            x is not null && y is not null
            && x with { SongIds = Array.Empty<int>(), AddedSongIds = Array.Empty<int>() } == y with { SongIds = Array.Empty<int>(), AddedSongIds = Array.Empty<int>() }
            && x.SongIds.SequenceEqual(y.SongIds)
            && x.AddedSongIds.SequenceEqual(y.AddedSongIds);

        public int GetHashCode(Api.Endpoints.PlaylistsEndpoints.PlaylistDto obj) => obj.Id;
    }
}
