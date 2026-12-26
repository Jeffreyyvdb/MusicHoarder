using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// <c>GET /api/albums</c> where the projection meets tenancy. The grouping rules themselves are
/// pinned by <c>AlbumProjectionTests</c>; this covers what the endpoint adds — which rows reach the
/// projection, and what a grantee's cards are allowed to be built from.
/// </summary>
public class ListAlbumsTests
{
    private static readonly Guid SecondAdminId = new("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task Only_built_songs_make_up_the_grid()
    {
        var options = NewOptions();
        await Seed(options,
            Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac"),
            Unbuilt(2, "Justice", "Cross"));

        var albums = await List(options, Admin(TestUsers.OwnerId));

        Assert.Equal("Discovery", Assert.Single(albums).Title);
    }

    [Fact]
    public async Task Unbuilt_songs_group_too_when_the_caller_asks_for_them()
    {
        // The song-detail panel resolves a song's album context against this set, so a row still in
        // the inbox has to land somewhere.
        var options = NewOptions();
        await Seed(options,
            Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac"),
            Unbuilt(2, "Justice", "Cross"));

        var albums = await List(options, Admin(TestUsers.OwnerId), builtOnly: false);

        // Ordered by artist, so Daft Punk precedes Justice.
        Assert.Equal(["Discovery", "Cross"], albums.Select(a => a.Title));
        // The unbuilt one has no folder, so it groups on its name key.
        Assert.Equal("justice::cross", albums[1].Key);
    }

    [Fact]
    public async Task Merging_is_what_folds_two_folders_of_one_album_together()
    {
        var options = NewOptions();
        await Seed(options,
            Built(1, "Kanye West", "Ye", "/dest/Kanye West/2018 - Ye/01.flac"),
            Built(2, "Kanye West", "Ye", "/dest/Kanye West/2021 - Ye/01.flac"));

        Assert.Equal(2, (await List(options, Admin(TestUsers.OwnerId), merge: false)).Count);

        var merged = Assert.Single(await List(options, Admin(TestUsers.OwnerId)));
        Assert.Equal(2, merged.TrackCount);
        Assert.Equal(2, merged.FolderKeys.Count);
    }

    [Fact]
    public async Task Another_owners_albums_are_invisible()
    {
        var options = NewOptions();
        await Seed(options, Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac"));

        Assert.Empty(await List(options, Admin(SecondAdminId)));
    }

    // ── what a grantee's cards may be built from ──────────────────────────────

    [Fact]
    public async Task A_grantees_albums_group_by_name_because_they_are_told_no_folder()
    {
        // The server can see the grantor's destination path; publishing it — even folded into a card
        // key — would leak their disk layout, which is exactly what SharedSongRowDto withholds.
        var options = NewOptions();
        await SeedUser(options, TestUsers.OwnerId, "jeffrey@example.com", "Jeffrey");
        await Seed(options, Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac"));
        await GrantAlbum(options, "daft punk", "discovery");

        var album = Assert.Single(await List(options, Member(TestUsers.FriendId)));

        Assert.Equal("daft punk::discovery", album.Key);
        Assert.Equal(["daft punk::discovery"], album.FolderKeys);
        Assert.DoesNotContain(album.FolderKeys, k => k.Contains('/'));
    }

    [Fact]
    public async Task A_members_own_albums_group_by_name_so_no_card_key_is_a_folder_on_the_server()
    {
        var options = NewOptions();
        var own = Built(1, "Daft Punk", "Discovery", "/srv/content/ab/cd/0123.flac");
        own.OwnerUserId = TestUsers.FriendId;
        await Seed(options, own);

        var album = Assert.Single(await List(options, Member(TestUsers.FriendId)));
        Assert.Equal(["daft punk::discovery"], album.FolderKeys);

        // The same row read by an admin who owns it keeps its folder key.
        var admins = Assert.Single(await List(options, Admin(TestUsers.FriendId)));
        Assert.Equal(["/srv/content/ab/cd"], admins.FolderKeys);
    }

    [Fact]
    public async Task A_grantors_spotify_save_history_never_dates_a_grantees_album()
    {
        // "Recently added" is an ordering, and an ordering built from someone's private save dates
        // publishes them just as surely as a field would.
        var options = NewOptions();
        await SeedUser(options, TestUsers.OwnerId, "jeffrey@example.com", "Jeffrey");
        var song = Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac");
        song.AcquiredAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await Seed(options, song);
        await SeedWishlistLink(options, songId: 1, spotifyAddedAtUtc: new DateTime(2015, 5, 5, 0, 0, 0, DateTimeKind.Utc));
        await GrantAlbum(options, "daft punk", "discovery");

        var granteeAlbum = Assert.Single(await List(options, Member(TestUsers.FriendId)));
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), granteeAlbum.AddedAtUtc);

        // ...while the owner's own card does use it, which is the whole point of the field.
        var ownerAlbum = Assert.Single(await List(options, Admin(TestUsers.OwnerId)));
        Assert.Equal(new DateTime(2015, 5, 5, 0, 0, 0, DateTimeKind.Utc), ownerAlbum.AddedAtUtc);
    }

    // ── the browse filters ────────────────────────────────────────────────────

    [Fact]
    public async Task The_artist_filter_matches_the_credit_and_every_discrete_artist()
    {
        var options = NewOptions();
        var collab = Built(2, "21 Savage", "Savage Mode II", "/dest/21 Savage/2020 - Savage Mode II/01.flac");
        collab.Artists = "21 Savage; Metro Boomin";
        await Seed(options, Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac"), collab);

        Assert.Equal("Discovery",
            Assert.Single(await List(options, Admin(TestUsers.OwnerId), artist: "Daft Punk")).Title);
        // Reachable from a name that only appears in the discrete credits.
        Assert.Equal("Savage Mode II",
            Assert.Single(await List(options, Admin(TestUsers.OwnerId), artist: "Metro Boomin")).Title);
    }

    [Fact]
    public async Task The_year_filter_covers_the_no_year_bucket()
    {
        var options = NewOptions();
        var dated = Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac");
        dated.Year = 2001;
        await Seed(options, dated, Built(2, "Justice", "Cross", "/dest/Justice/Cross/01.flac"));

        Assert.Equal("Discovery",
            Assert.Single(await List(options, Admin(TestUsers.OwnerId), year: "2001")).Title);
        Assert.Equal("Cross",
            Assert.Single(await List(options, Admin(TestUsers.OwnerId), year: "unknown")).Title);
    }

    [Fact]
    public async Task The_unreleased_filter_narrows_to_leaked_material()
    {
        var options = NewOptions();
        var leak = Built(1, "Kanye West", "Yandhi", "/dest/Kanye West/Yandhi/01.flac");
        leak.MatchedBy = "YeTracker";
        leak.MatchWarnings = """["category:unreleased"]""";
        var released = Built(2, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac");
        released.MatchedBy = "SpotifyAPI";
        released.EnrichmentStatus = EnrichmentStatus.Matched;
        released.Isrc = "GBDUW0000059";
        await Seed(options, leak, released);

        var albums = await List(options, Admin(TestUsers.OwnerId), unreleased: true);

        Assert.Equal("Yandhi", Assert.Single(albums).Title);
    }

    [Fact]
    public async Task Unreleased_filter_skips_shared_rows_completely()
    {
        var dbName = Guid.NewGuid().ToString();
        var dbRoot = new Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot();
        var seedOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, dbRoot)
            .Options;

        await SeedUser(seedOptions, TestUsers.OwnerId, "owner@example.com", "Owner");
        var sharedLeak = Built(1, "Kanye West", "Yandhi", "/dest/Kanye West/Yandhi/01.flac");
        sharedLeak.MatchedBy = "YeTracker";
        sharedLeak.MatchWarnings = """["category:unreleased"]""";
        sharedLeak.IsUnreleased = true;
        await Seed(seedOptions, sharedLeak);
        await GrantAlbum(seedOptions, "kanye west", "yandhi");

        var userSongStateQueries = 0;
        var songQueries = 0;
        var countedOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, dbRoot)
            .EnableServiceProviderCaching(false)
            .LogTo(
                msg =>
                {
                    if (msg.Contains("EntityType: UserSongState", StringComparison.Ordinal))
                        Interlocked.Increment(ref userSongStateQueries);
                    if (msg.Contains("EntityType: SongMetadata", StringComparison.Ordinal))
                        Interlocked.Increment(ref songQueries);
                },
                [Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.QueryExecutionPlanned])
            .Options;

        var albums = await List(countedOptions, Member(TestUsers.FriendId), unreleased: true);

        Assert.Empty(albums);
        Assert.Equal(0, userSongStateQueries);
        // Only the caller's own-rows query ran; the granted slice was skipped entirely.
        Assert.Equal(1, songQueries);
    }

    [Fact]
    public async Task Shared_albums_match_builtOnly_multi_slice_user_state_and_disc_tie_breaking()
    {
        var options = NewOptions();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await SeedUser(options, TestUsers.OwnerId, "owner1@example.com", "Owner One");
        await SeedUser(options, SecondAdminId, "owner2@example.com", "Owner Two");

        // Disc 2 inserted before Disc 1 with different Genre/Label/HasCoverArt to verify that
        // DiscNumber sorting preserves AlbumProjection.Build's first-row arrival order.
        var disc2 = Built(10, "Daft Punk", "Alive", "/dest/Daft Punk/Alive/2-01.flac");
        disc2.DiscNumber = 2;
        disc2.TrackNumber = 1;
        disc2.Genre = "SecondDiscGenre";
        disc2.Label = "SecondDiscLabel";
        disc2.HasCoverArt = true;

        var disc1 = Built(11, "Daft Punk", "Alive", "/dest/Daft Punk/Alive/1-01.flac");
        disc1.DiscNumber = 1;
        disc1.TrackNumber = 1;
        disc1.Genre = "FirstDiscGenre";
        disc1.Label = "FirstDiscLabel";
        disc1.HasCoverArt = true;

        // Whitespace-only DestinationPath with null AudioAssetId => unbuilt.
        var whitespaceUnbuilt = Unbuilt(12, "Justice", "Cross");
        whitespaceUnbuilt.OwnerUserId = SecondAdminId;
        whitespaceUnbuilt.LibraryBuildStatus = LibraryBuildStatus.Done;
        whitespaceUnbuilt.DestinationPath = "   ";

        // Null DestinationPath with AudioAssetId => built.
        var assetBuilt = Unbuilt(13, "Justice", "Woman");
        assetBuilt.OwnerUserId = SecondAdminId;
        assetBuilt.LibraryBuildStatus = LibraryBuildStatus.Done;
        assetBuilt.DestinationPath = null;
        assetBuilt.AudioAssetId = 77;

        await Seed(options, disc2, disc1, whitespaceUnbuilt, assetBuilt);

        await using (var db = new MusicHoarderDbContext(options))
        {
            db.LibraryShareGrants.AddRange(
                new LibraryShareGrant
                {
                    OwnerUserId = TestUsers.OwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Album,
                    ArtistKey = "daft punk",
                    AlbumKey = "alive",
                    CreatedAtUtc = stamp,
                },
                new LibraryShareGrant
                {
                    OwnerUserId = SecondAdminId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Artist,
                    ArtistKey = "justice",
                    CreatedAtUtc = stamp,
                });
            db.UserSongStates.Add(new UserSongState
            {
                UserId = TestUsers.FriendId,
                SongId = 11,
                PlayCount = 9,
                LikedAtUtc = stamp,
            });
            await db.SaveChangesAsync();
        }

        var builtOnlyAlbums = await List(options, Member(TestUsers.FriendId), builtOnly: true);
        Assert.Equal(["Alive", "Woman"], builtOnlyAlbums.Select(a => a.Title).ToArray());

        var alive = builtOnlyAlbums[0];
        Assert.Equal("FirstDiscGenre", alive.Genre);
        Assert.Equal("FirstDiscLabel", alive.Label);
        Assert.Equal(11, alive.CoverSongId);
        Assert.Equal(9, alive.PlayCount);

        var allAlbums = await List(options, Member(TestUsers.FriendId), builtOnly: false);
        Assert.Equal(["Alive", "Cross", "Woman"], allAlbums.Select(a => a.Title).ToArray());
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static CurrentUser Admin(Guid id) => new(id, "admin@test.local", UserRole.Admin, "Admin");
    private static CurrentUser Member(Guid id) => new(id, "member@test.local", UserRole.Member, "Member");

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    [Fact]
    public async Task Genre_decade_and_format_filters_combine_before_album_grouping()
    {
        var options = NewOptions();
        var jazzFlac90s = Built(1, "Miles Davis", "Doo-Bop", "/dest/Miles Davis/1992 - Doo-Bop/01.flac");
        jazzFlac90s.Genre = "Jazz; Hip Hop";
        jazzFlac90s.Year = 1992;
        jazzFlac90s.Extension = ".flac";
        jazzFlac90s.Bitrate = 950;

        var jazzMp390s = Built(2, "Miles Davis", "Doo-Bop", "/dest/Miles Davis/1992 - Doo-Bop/02.mp3");
        jazzMp390s.Genre = "Jazz; Hip Hop";
        jazzMp390s.Year = 1992;
        jazzMp390s.Extension = ".mp3";
        jazzMp390s.Bitrate = 320;

        var rockFlac00s = Built(3, "Radiohead", "Kid A", "/dest/Radiohead/2000 - Kid A/01.flac");
        rockFlac00s.Genre = "Electronic; Rock";
        rockFlac00s.Year = 2000;
        rockFlac00s.Extension = ".flac";

        var unknownYear = Built(4, "Burial", "Untrue", "/dest/Burial/Untrue/01.mp3");
        unknownYear.Genre = "Electronic";
        unknownYear.Year = null;
        unknownYear.Extension = ".mp3";

        await Seed(options, jazzFlac90s, jazzMp390s, rockFlac00s, unknownYear);

        // Combined genre + decade + lossless narrows inside the album before grouping: only track 1 remains.
        var combined = await List(options, Admin(TestUsers.OwnerId), genre: "hip hop", decade: "1990s", format: "lossless");
        var single = Assert.Single(combined);
        Assert.Equal("Doo-Bop", single.Title);
        Assert.Equal(1, single.TrackCount);
        Assert.Equal([1], single.TrackIds);

        // Lossy + unknown decade picks Burial only.
        var lossyUnknown = await List(options, Admin(TestUsers.OwnerId), decade: "unknown", format: "lossy");
        Assert.Equal("Untrue", Assert.Single(lossyUnknown).Title);
    }

    [Fact]
    public async Task Genre_and_decade_indexes_split_tags_fold_case_and_match_album_counts()
    {
        var options = NewOptions();
        var s1 = Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac");
        s1.Genre = "Electronic; French House";
        s1.Year = 2001;
        s1.Extension = ".flac";
        s1.HasCoverArt = true;

        var s2 = Built(2, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/02.flac");
        s2.Genre = "electronic; french house";
        s2.Year = 2001;
        s2.Extension = ".flac";

        var s3 = Built(3, "Aphex Twin", "Selected Ambient Works", "/dest/Aphex Twin/1992 - SAW/01.mp3");
        s3.Genre = "Electronic; Ambient";
        s3.Year = 1992;
        s3.Extension = ".mp3";

        var s4 = Built(4, "Unknown Artist", "Untitled", "/dest/Unknown/Untitled/01.mp3");
        s4.Genre = null;
        s4.Year = null;
        s4.Extension = ".mp3";

        await Seed(options, s1, s2, s3, s4);

        var genres = await ListGenres(options, Admin(TestUsers.OwnerId));
        Assert.Equal(["Ambient", "Electronic", "French House"], genres.Select(g => g.Label));

        var electronic = genres.Single(g => g.Label == "Electronic");
        Assert.Equal(2, electronic.AlbumCount);
        Assert.Equal(3, electronic.TrackCount);
        Assert.Equal(1, electronic.CoverSongId);

        // Index album count matches filtered GET /api/albums?genre=Electronic.
        var electronicAlbums = await List(options, Admin(TestUsers.OwnerId), genre: electronic.Key);
        Assert.Equal(electronic.AlbumCount, electronicAlbums.Count);

        var decades = await ListDecades(options, Admin(TestUsers.OwnerId));
        Assert.Equal(["2000s", "1990s", "unknown"], decades.Select(d => d.Key));
        Assert.Equal(1, decades[0].AlbumCount);
        Assert.Equal(2, decades[0].TrackCount);
        Assert.Equal(1, decades[2].AlbumCount);
        Assert.Equal("Unknown", decades[2].Label);
        Assert.Null(decades[2].StartYear);
    }

    [Fact]
    public async Task Shared_member_sees_only_granted_genres_decades_and_formats_without_host_paths()
    {
        var options = NewOptions();
        await SeedUser(options, TestUsers.OwnerId, "jeffrey@example.com", "Jeffrey");

        var sharedFlac = Built(1, "Daft Punk", "Discovery", "/dest/Daft Punk/2001 - Discovery/01.flac");
        sharedFlac.Genre = "Electronic; House";
        sharedFlac.Year = 2001;
        sharedFlac.Extension = ".flac";
        sharedFlac.Bitrate = 1000;

        var privateMp3 = Built(2, "Miles Davis", "Kind of Blue", "/dest/Miles Davis/1959 - Kind of Blue/01.mp3");
        privateMp3.Genre = "Jazz";
        privateMp3.Year = 1959;
        privateMp3.Extension = ".mp3";

        await Seed(options, sharedFlac, privateMp3);
        await GrantAlbum(options, "daft punk", "discovery");

        var memberGenres = await ListGenres(options, Member(TestUsers.FriendId));
        Assert.Equal(["Electronic", "House"], memberGenres.Select(g => g.Label));

        var memberDecades = await ListDecades(options, Member(TestUsers.FriendId));
        Assert.Equal(["2000s"], memberDecades.Select(d => d.Key));

        var memberLossless = await List(options, Member(TestUsers.FriendId), genre: "Electronic", format: "lossless");
        var album = Assert.Single(memberLossless);
        Assert.Equal("daft punk::discovery", album.Key);
        Assert.DoesNotContain(album.FolderKeys, k => k.Contains('/'));

        Assert.Empty(await List(options, Member(TestUsers.FriendId), format: "lossy"));
    }

    private static async Task<List<AlbumSummaryDto>> List(
        DbContextOptions<MusicHoarderDbContext> options,
        CurrentUser caller,
        bool builtOnly = true,
        bool merge = true,
        string? artist = null,
        string? year = null,
        bool unreleased = false,
        string? genre = null,
        string? decade = null,
        string? format = null)
    {
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var result = await AlbumsEndpoints.ListAlbums(
            db, TestLibraryScope.For(caller), CancellationToken.None,
            builtOnly, merge, artist, year, unreleased, genre, decade, format);
        var payload = result.GetType().GetProperty("Value")!.GetValue(result)!;
        return (List<AlbumSummaryDto>)payload.GetType().GetProperty("Albums")!.GetValue(payload)!;
    }

    private static async Task<List<GenreIndexItemDto>> ListGenres(
        DbContextOptions<MusicHoarderDbContext> options,
        CurrentUser caller,
        bool builtOnly = true,
        string? format = null)
    {
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var result = await AlbumsEndpoints.ListGenres(
            db, TestLibraryScope.For(caller), CancellationToken.None, builtOnly, format);
        var payload = result.GetType().GetProperty("Value")!.GetValue(result)!;
        return (List<GenreIndexItemDto>)payload.GetType().GetProperty("Genres")!.GetValue(payload)!;
    }

    private static async Task<List<DecadeIndexItemDto>> ListDecades(
        DbContextOptions<MusicHoarderDbContext> options,
        CurrentUser caller,
        bool builtOnly = true,
        string? format = null)
    {
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var result = await AlbumsEndpoints.ListDecades(
            db, TestLibraryScope.For(caller), CancellationToken.None, builtOnly, format);
        var payload = result.GetType().GetProperty("Value")!.GetValue(result)!;
        return (List<DecadeIndexItemDto>)payload.GetType().GetProperty("Decades")!.GetValue(payload)!;
    }

    private static async Task Seed(
        DbContextOptions<MusicHoarderDbContext> options, params SongMetadata[] songs)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
    }

    private static async Task SeedUser(
        DbContextOptions<MusicHoarderDbContext> options, Guid id, string email, string? displayName)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.Users.Add(new User
        {
            Id = id,
            Email = email,
            EmailNormalized = User.Normalize(email),
            DisplayName = displayName,
            Role = UserRole.Admin,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedWishlistLink(
        DbContextOptions<MusicHoarderDbContext> options, int songId, DateTime spotifyAddedAtUtc)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = TestUsers.OwnerId,
            Artist = "Daft Punk",
            Title = "One More Time",
            DownloadedSongId = songId,
            SpotifyAddedAtUtc = spotifyAddedAtUtc,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task GrantAlbum(
        DbContextOptions<MusicHoarderDbContext> options, string artistKey, string albumKey)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.LibraryShareGrants.Add(new LibraryShareGrant
        {
            OwnerUserId = TestUsers.OwnerId,
            GranteeUserId = TestUsers.FriendId,
            Scope = ShareGrantScope.Album,
            ArtistKey = artistKey,
            AlbumKey = albumKey,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static SongMetadata Built(int id, string artist, string album, string destinationPath)
    {
        var song = Unbuilt(id, artist, album);
        song.DestinationPath = destinationPath;
        song.LibraryBuildStatus = LibraryBuildStatus.Done;
        return song;
    }

    private static SongMetadata Unbuilt(int id, string artist, string album) => new()
    {
        Id = id,
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = $"/music/{id}.mp3",
        FileName = $"{id}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        Artist = artist,
        AlbumArtist = artist,
        Album = album,
        Title = $"track {id}",
        LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };
}
