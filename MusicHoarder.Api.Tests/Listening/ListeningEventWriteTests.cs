using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Listening;

public class ListeningEventWriteTests
{
    [Fact]
    public async Task A_grantee_play_appends_one_event_for_the_grantee_not_the_owner()
    {
        var options = NewOptions();
        await Seed(options);

        await using (var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(Member)))
        {
            await SongsEndpoints.ReportPlayed(
                1, db, TestLibraryScope.For(Member), new TestCurrentUserAccessor(Member), CancellationToken.None);
        }

        await using var verify = new MusicHoarderDbContext(options);
        var played = Assert.Single(await verify.ListeningEvents.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(TestUsers.FriendId, played.UserId);
        Assert.Equal("One More Time", played.Title);
        Assert.Equal(1, Assert.Single(await verify.UserSongStates.ToListAsync()).PlayCount);
    }

    private static CurrentUser Member =>
        new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static async Task Seed(DbContextOptions<MusicHoarderDbContext> options, bool ungranted = false)
    {
        await using var db = new MusicHoarderDbContext(options);
        db.Songs.Add(Song(1, "Daft Punk", "Discovery", "One More Time"));
        if (ungranted)
            db.Songs.Add(Song(2, "Justice", "Cross", "D.A.N.C.E."));

        db.LibraryShareGrants.Add(new LibraryShareGrant
        {
            OwnerUserId = TestUsers.OwnerId,
            GranteeUserId = TestUsers.FriendId,
            Scope = ShareGrantScope.Album,
            ArtistKey = "daft punk",
            AlbumKey = "discovery",
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static SongMetadata Song(int id, string artist, string album, string title) => new()
    {
        Id = id,
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = $"/music/{id}.mp3",
        FileName = $"{title}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        Artist = artist,
        Album = album,
        Title = title,
        Genre = "House; Electronic",
        DurationSeconds = 320,
        LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };
}
