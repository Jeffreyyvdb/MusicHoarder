using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Listening;

public class SkipWriteTests
{
    private static CurrentUser Admin =>
        new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");

    private static CurrentUser Member =>
        new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    private static SkipReport Report(
        int songId, Guid? id = null, DateTime? at = null, double? position = 12.5, string? source = "app") =>
        new(id ?? Guid.NewGuid(), songId, at ?? DateTime.UtcNow.AddMinutes(-1), position, source);

    [Fact]
    public async Task An_owner_skip_is_stored_with_the_songs_tags_and_the_listeners_id()
    {
        var options = await SeedAsync();
        var id = Guid.NewGuid();
        var at = DateTime.UtcNow.AddMinutes(-3);

        var recorded = await Send(options, Admin, Report(1, id, at, 42.5, "system"));

        Assert.Equal(1, recorded);
        await using var verify = new MusicHoarderDbContext(options);
        var skip = Assert.Single(await verify.SongSkips.ToListAsync());
        Assert.Equal(TestUsers.OwnerId, skip.UserId);
        Assert.Equal(id, skip.ClientId);
        Assert.Equal(1, skip.SongId);
        Assert.Equal(at, skip.SkippedAtUtc);
        Assert.Equal(42.5, skip.PositionSeconds);
        Assert.Equal(SkipSource.System, skip.Source);
        Assert.Equal("One More Time", skip.Title);
        Assert.Equal("Daft Punk", skip.Artist);
        Assert.Equal("Discovery", skip.Album);
        Assert.Equal("House; Electronic", skip.Genre);
        Assert.Equal(320, skip.DurationSeconds);
    }

    [Fact]
    public async Task A_members_skip_of_a_granted_song_is_stored_for_the_member()
    {
        var options = await SeedAsync();

        var recorded = await Send(options, Member, Report(1));

        Assert.Equal(1, recorded);
        await using var verify = new MusicHoarderDbContext(options);
        var skip = Assert.Single(await verify.SongSkips.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(TestUsers.FriendId, skip.UserId);
        Assert.Equal("One More Time", skip.Title);
    }

    [Fact]
    public async Task A_null_entry_in_the_batch_is_ignored()
    {
        var options = await SeedAsync();

        var recorded = await Send(options, Admin, null!, Report(1));

        Assert.Equal(1, recorded);
    }

    [Fact]
    public async Task Unknown_ungranted_and_deleted_songs_are_dropped_with_the_same_answer()
    {
        var options = await SeedAsync();

        var recorded = await Send(options, Member, Report(2), Report(999));
        var deleted = await Send(options, Admin, Report(3));

        Assert.Equal(0, recorded);
        Assert.Equal(0, deleted);
        await using var verify = new MusicHoarderDbContext(options);
        Assert.Empty(await verify.SongSkips.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task A_member_cannot_skip_the_owners_ungranted_song_by_id()
    {
        var options = await SeedAsync();

        await Send(options, Member, Report(1), Report(2));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal([1], (await verify.SongSkips.IgnoreQueryFilters().ToListAsync()).Select(s => s.SongId));
    }

    [Fact]
    public async Task A_repeated_id_in_one_batch_and_across_batches_is_recorded_once()
    {
        var options = await SeedAsync();
        var id = Guid.NewGuid();

        var first = await Send(options, Admin, Report(1, id), Report(1, id));
        var second = await Send(options, Admin, Report(1, id), Report(1));

        Assert.Equal(1, first);
        Assert.Equal(1, second);
        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal(2, await verify.SongSkips.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task The_same_client_id_from_two_accounts_is_two_skips()
    {
        var options = await SeedAsync();
        var id = Guid.NewGuid();

        await Send(options, Admin, Report(1, id));
        await Send(options, Member, Report(1, id));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal(2, await verify.SongSkips.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task A_time_far_in_the_future_is_clamped_to_now_and_a_near_one_is_kept()
    {
        var options = await SeedAsync();
        var near = DateTime.UtcNow.AddMinutes(2);
        var before = DateTime.UtcNow;

        await Send(options, Admin, Report(1, at: DateTime.UtcNow.AddHours(3)), Report(1, at: near));

        await using var verify = new MusicHoarderDbContext(options);
        var stored = await verify.SongSkips.OrderBy(s => s.Id).ToListAsync();
        Assert.InRange(stored[0].SkippedAtUtc, before, DateTime.UtcNow);
        Assert.Equal(near, stored[1].SkippedAtUtc);
    }

    [Fact]
    public async Task An_entry_older_than_ninety_days_is_dropped()
    {
        var options = await SeedAsync();

        var recorded = await Send(
            options, Admin, Report(1, at: DateTime.UtcNow.AddDays(-91)), Report(1, at: DateTime.UtcNow.AddDays(-89)));

        Assert.Equal(1, recorded);
    }

    [Theory]
    [InlineData(-3.0, null)]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(0.0, 0.0)]
    [InlineData(100.0, 100.0)]
    [InlineData(5000.0, 320.0)]
    public async Task Position_is_nulled_when_unusable_and_clamped_to_the_duration(double sent, double? stored)
    {
        var options = await SeedAsync();

        await Send(options, Admin, Report(1, position: sent));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal(stored, (await verify.SongSkips.SingleAsync()).PositionSeconds);
    }

    [Fact]
    public async Task A_missing_position_stays_null()
    {
        var options = await SeedAsync();

        await Send(options, Admin, Report(1, position: null));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Null((await verify.SongSkips.SingleAsync()).PositionSeconds);
    }

    [Theory]
    [InlineData("app", SkipSource.App)]
    [InlineData("system", SkipSource.System)]
    [InlineData("widget", SkipSource.Widget)]
    [InlineData("assistant", SkipSource.Assistant)]
    [InlineData("ASSISTANT", SkipSource.Assistant)]
    [InlineData("carplay", SkipSource.App)]
    [InlineData(null, SkipSource.App)]
    public async Task Source_is_stored_as_the_enum_and_an_unknown_one_becomes_app(string? sent, SkipSource stored)
    {
        var options = await SeedAsync();

        await Send(options, Admin, Report(1, source: sent));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal(stored, (await verify.SongSkips.SingleAsync()).Source);
    }

    [Fact]
    public async Task More_than_two_hundred_entries_are_rejected_and_two_hundred_are_not()
    {
        var options = await SeedAsync();
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(Admin));

        var tooMany = await Call(db, Admin, Enumerable.Range(0, 201).Select(_ => Report(1)).ToArray());
        Assert.Equal(StatusCodes.Status400BadRequest, (tooMany as IStatusCodeHttpResult)?.StatusCode);
        Assert.Empty(await db.SongSkips.ToListAsync());

        var max = await Call(db, Admin, Enumerable.Range(0, 200).Select(_ => Report(1)).ToArray());
        Assert.Equal(200, Recorded(max));
    }

    [Fact]
    public async Task An_empty_batch_records_nothing()
    {
        var options = await SeedAsync();
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(Admin));

        Assert.Equal(0, Recorded(await Call(db, Admin)));
        Assert.Equal(0, Recorded(await ListeningEndpoints.ReportSkips(
            new SkipBatch(null), db, TestLibraryScope.For(Admin), new TestCurrentUserAccessor(Admin),
            CancellationToken.None)));
    }

    [Fact]
    public async Task A_long_tag_is_clipped_to_the_column_length()
    {
        var options = await SeedAsync();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var song = await seed.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == 1);
            song.Title = new string('t', 600);
            await seed.SaveChangesAsync();
        }

        await Send(options, Admin, Report(1));

        await using var verify = new MusicHoarderDbContext(options);
        Assert.Equal(SongTags.MaxTextLength, (await verify.SongSkips.SingleAsync()).Title.Length);
    }

    private static async Task<int> Send(
        DbContextOptions<MusicHoarderDbContext> options, CurrentUser caller, params SkipReport[] reports)
    {
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        return Recorded(await Call(db, caller, reports));
    }

    private static Task<IResult> Call(MusicHoarderDbContext db, CurrentUser caller, params SkipReport[] reports) =>
        ListeningEndpoints.ReportSkips(
            new SkipBatch(reports), db, TestLibraryScope.For(caller), new TestCurrentUserAccessor(caller),
            CancellationToken.None);

    private static int Recorded(IResult result) => Assert.IsType<Ok<SkipsRecorded>>(result).Value!.Recorded;

    private static async Task<DbContextOptions<MusicHoarderDbContext>> SeedAsync()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new MusicHoarderDbContext(options);
        db.Songs.Add(Song(1, "Daft Punk", "Discovery", "One More Time"));
        db.Songs.Add(Song(2, "Justice", "Cross", "D.A.N.C.E."));
        var gone = Song(3, "Daft Punk", "Discovery", "Gone");
        gone.DeletedAtUtc = DateTime.UtcNow;
        db.Songs.Add(gone);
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
        return options;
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
