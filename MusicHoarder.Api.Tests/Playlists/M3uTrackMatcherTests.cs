using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Playlists;

public sealed class M3uTrackMatcherTests
{
    private static readonly CurrentUser Admin = new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");
    private static readonly CurrentUser Member = new(
        TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    private readonly M3uTrackMatcher _matcher = new();

    [Fact]
    public async Task Matches_in_strict_order_path_suffix_then_filename_then_extinf_metadata()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, Admin.Id, "M83", "Midnight City", "02 Midnight City.flac",
                    sourcePath: "/src/M83/Hurry Up/02 Midnight City.flac",
                    destinationPath: "/dest/M83/Hurry Up/02 Midnight City.flac"),
                MakeSong(2, Admin.Id, "M83", "Midnight City (Live)", "02 Midnight City.flac",
                    sourcePath: "/src/M83/Live/02 Midnight City.flac",
                    destinationPath: "/dest/M83/Live/02 Midnight City.flac"),
                MakeSong(3, Admin.Id, "Kavinsky", "Nightcall", "01 Nightcall.flac",
                    sourcePath: "/src/Kavinsky/OutRun/01 Nightcall.flac",
                    destinationPath: "/dest/Kavinsky/OutRun/01 Nightcall.flac"),
                MakeSong(4, Admin.Id, "HOME", "Resonance", "08 Resonance.flac",
                    sourcePath: "/src/HOME/Odyssey/08 Resonance.flac",
                    destinationPath: "/dest/HOME/Odyssey/08 Resonance.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            // Path suffix match: different root prefix, matches song 2's Live/02 Midnight City.flac over song 1
            "#EXTINF:243,M83 - Midnight City\n" +
            "D:\\OldPC\\Music\\M83\\Live\\02 Midnight City.flac\n" +
            // Filename match: different folder, exact filename matches song 3
            "#EXTINF:258,Wrong Artist - Wrong Title\n" +
            "/completely/different/01 Nightcall.flac\n" +
            // Metadata match: different filename and folder, #EXTINF matches song 4
            "#EXTINF:212,HOME - Resonance\n" +
            "/downloads/random-name.mp3\n" +
            // Unmatched entry
            "#EXTINF:225,Unknown - Demo Track\n" +
            "/downloads/missing.flac\n";

        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal(3, result.Matched.Count);
        Assert.Equal(0, result.DuplicateCount);

        Assert.Equal(2, result.Matched[0].SongId);
        Assert.Equal(M3uMatchReasons.Path, result.Matched[0].MatchReason);

        Assert.Equal(3, result.Matched[1].SongId);
        Assert.Equal(M3uMatchReasons.FileName, result.Matched[1].MatchReason);

        Assert.Equal(4, result.Matched[2].SongId);
        Assert.Equal(M3uMatchReasons.Metadata, result.Matched[2].MatchReason);

        var unmatched = Assert.Single(result.Unmatched);
        Assert.Equal("Unknown - Demo Track", unmatched.DisplayText);
    }

    [Fact]
    public async Task Deduplicates_repeated_matched_songs_preserving_first_occurrence_order()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(10, Admin.Id, "Daft Punk", "One More Time", "01 One More Time.flac",
                    sourcePath: "/src/Daft Punk/Discovery/01 One More Time.flac"),
                MakeSong(11, Admin.Id, "Justice", "Genesis", "01 Genesis.flac",
                    sourcePath: "/src/Justice/Cross/01 Genesis.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            "#EXTINF:320,Daft Punk - One More Time\n" +
            "/other/Discovery/01 One More Time.flac\n" +
            "#EXTINF:234,Justice - Genesis\n" +
            "/other/Cross/01 Genesis.flac\n" +
            // Second reference to song 10 via metadata
            "#EXTINF:320,Daft Punk - One More Time\n" +
            "/elsewhere/copy.mp3\n";

        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal([10, 11], result.Matched.Select(m => m.SongId).ToArray());
        Assert.Equal(1, result.DuplicateCount);
        Assert.Empty(result.Unmatched);
    }

    [Fact]
    public async Task Member_matching_is_strictly_scoped_through_library_scope_resolver()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, Admin.Id, "Shared Artist", "Shared Track", "shared.flac",
                    sourcePath: "/admin/Shared Artist/Album/shared.flac",
                    destinationPath: "/dest/Shared Artist/Album/shared.flac",
                    buildStatus: LibraryBuildStatus.Done),
                MakeSong(2, Admin.Id, "Private Artist", "Secret Track", "secret.flac",
                    sourcePath: "/admin/Private Artist/Album/secret.flac",
                    destinationPath: "/dest/Private Artist/Album/secret.flac",
                    buildStatus: LibraryBuildStatus.Done));
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = Admin.Id,
                GranteeUserId = Member.Id,
                Scope = ShareGrantScope.Artist,
                ArtistKey = TitleNormalizer.NormalizeArtistKey("Shared Artist"),
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            "#EXTINF:200,Shared Artist - Shared Track\n" +
            "Shared Artist/Album/shared.flac\n" +
            "#EXTINF:200,Private Artist - Secret Track\n" +
            "Private Artist/Album/secret.flac\n";

        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Member);
        var result = await _matcher.MatchAsync(db, Scope(Member), parsed.Entries);

        var matched = Assert.Single(result.Matched);
        Assert.Equal(1, matched.SongId);

        var unmatched = Assert.Single(result.Unmatched);
        Assert.Equal("Private Artist - Secret Track", unmatched.DisplayText);
    }

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase($"m3u-matcher-{Guid.NewGuid()}")
            .Options;

    private static MusicHoarderDbContext Context(DbContextOptions<MusicHoarderDbContext> options, CurrentUser user) =>
        new(options, new TestCurrentUserAccessor(user));

    private static ILibraryScopeResolver Scope(CurrentUser user) =>
        new LibraryScopeResolver(new TestCurrentUserAccessor(user), new SharedLibraryGrantResolver());

    private static SongMetadata MakeSong(
        int id,
        Guid ownerId,
        string artist,
        string title,
        string fileName,
        string sourcePath,
        string? destinationPath = null,
        LibraryBuildStatus buildStatus = LibraryBuildStatus.Done) =>
        new()
        {
            Id = id,
            OwnerUserId = ownerId,
            Artist = artist,
            AlbumArtist = artist,
            Title = title,
            Album = "Test Album",
            FileName = fileName,
            Extension = Path.GetExtension(fileName),
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            FileSizeBytes = 1000,
            DurationSeconds = 200,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            LibraryBuildStatus = buildStatus,
        };
}
