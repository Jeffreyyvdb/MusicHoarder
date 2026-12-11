using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Endpoints;

public class DuplicatesEndpointsTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task Resolve_PinsKeeper_FlagsLosers()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac"),
            CreateSong(2, "/b/track.mp3"),
            CreateSong(3, "/c/track.mp3"));
        await db.SaveChangesAsync();

        var result = await DuplicatesEndpoints.Resolve(
            new DuplicateResolveRequest(KeeperId: 2, LoserIds: [1, 3]), db, CancellationToken.None);

        AssertStatus(result, 200);
        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(2, songs[0].DuplicateOfId);
        Assert.False(songs[1].IsDuplicate);
        Assert.NotNull(songs[1].DuplicateKeeperPinnedAtUtc);
        Assert.True(songs[2].IsDuplicate);
        Assert.Equal(2, songs[2].DuplicateOfId);
    }

    [Fact]
    public async Task Resolve_KeeperInLosers_IsBadRequest()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));
        db.Songs.AddRange(CreateSong(1, "/a/track.flac"), CreateSong(2, "/b/track.mp3"));
        await db.SaveChangesAsync();

        var result = await DuplicatesEndpoints.Resolve(
            new DuplicateResolveRequest(KeeperId: 1, LoserIds: [1, 2]), db, CancellationToken.None);

        AssertStatus(result, 400);
    }

    [Fact]
    public async Task Resolve_ForeignSong_IsNotFound()
    {
        // The per-user query filter must hide another owner's song — resolving against it 404s.
        var options = CreateOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(CreateSong(1, "/a/track.flac", owner: Guid.NewGuid()));
            seed.Songs.Add(CreateSong(2, "/b/track.mp3", owner: Owner));
            await seed.SaveChangesAsync();
        }

        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));
        var result = await DuplicatesEndpoints.Resolve(
            new DuplicateResolveRequest(KeeperId: 2, LoserIds: [1]), db, CancellationToken.None);

        AssertStatus(result, 404);
    }

    [Fact]
    public async Task Dismiss_CreatesDismissedLinks_AndClearsInSetFlags()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));
        var a = CreateSong(1, "/a/track.flac");
        var b = CreateSong(2, "/b/track.mp3");
        b.MarkAsDuplicate(1, DuplicateFlagOwner.Detection);
        var c = CreateSong(3, "/c/other.mp3");
        c.MarkAsDuplicate(99, DuplicateFlagOwner.Detection); // flagged against a song OUTSIDE the dismissed set — must keep its flag
        db.Songs.AddRange(a, b, c);
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = Owner,
            SongIdLow = 1,
            SongIdHigh = 2,
            Status = DuplicateLinkStatus.Active,
            Confidence = DuplicateConfidence.Confirmed,
            Reasons = DuplicateMatchReason.ExactFingerprint,
            DetectedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var result = await DuplicatesEndpoints.Dismiss(
            new DuplicateDismissRequest([1, 2, 3]), db, new StubCurrentUser(Owner), CancellationToken.None);

        AssertStatus(result, 200);

        // All 3 pairs among the set are dismissed: the existing link flipped, the other two created.
        var links = await db.SongDuplicateLinks.OrderBy(l => l.SongIdLow).ThenBy(l => l.SongIdHigh).ToListAsync();
        Assert.Equal(3, links.Count);
        Assert.All(links, l => Assert.Equal(DuplicateLinkStatus.Dismissed, l.Status));
        Assert.All(links, l => Assert.NotNull(l.DismissedAtUtc));

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[1].IsDuplicate); // was flagged against song 1 (in set) — cleared
        Assert.True(songs[2].IsDuplicate);  // flagged against 99 (outside set) — kept
    }

    [Fact]
    public async Task Dismiss_FewerThanTwoIds_IsBadRequest()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));

        var result = await DuplicatesEndpoints.Dismiss(
            new DuplicateDismissRequest([1]), db, new StubCurrentUser(Owner), CancellationToken.None);

        AssertStatus(result, 400);
    }

    [Fact]
    public async Task Unresolve_RestoresPriorDuplicateFlagsAndPins()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));
        var priorPin = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var s1 = CreateSong(1, "/a/track.flac");
        s1.DuplicateKeeperPinnedAtUtc = priorPin;
        var s2 = CreateSong(2, "/b/track.mp3");
        s2.MarkAsDuplicate(1, DuplicateFlagOwner.Detection);
        var s3 = CreateSong(3, "/c/track.mp3");
        db.Songs.AddRange(s1, s2, s3);
        await db.SaveChangesAsync();

        var resolveResult = await DuplicatesEndpoints.Resolve(
            new DuplicateResolveRequest(KeeperId: s2.Id, LoserIds: [s1.Id, s3.Id]), db, CancellationToken.None);
        AssertStatus(resolveResult, 200);

        var resolvePayload = ((Microsoft.AspNetCore.Http.IValueHttpResult)resolveResult).Value!;
        var previousStates = (DuplicateSongStateSnapshot[])resolvePayload.GetType()
            .GetProperty("PreviousStates")!.GetValue(resolvePayload)!;

        var unresolveResult = await DuplicatesEndpoints.Unresolve(
            new DuplicateUnresolveRequest(previousStates), db, CancellationToken.None);
        AssertStatus(unresolveResult, 200);

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[0].IsDuplicate);
        Assert.Null(songs[0].DuplicateOfId);
        Assert.Equal(priorPin, songs[0].DuplicateKeeperPinnedAtUtc);

        Assert.True(songs[1].IsDuplicate);
        Assert.Equal(s1.Id, songs[1].DuplicateOfId);
        Assert.Null(songs[1].DuplicateKeeperPinnedAtUtc);

        Assert.False(songs[2].IsDuplicate);
        Assert.Null(songs[2].DuplicateOfId);
        Assert.Null(songs[2].DuplicateKeeperPinnedAtUtc);
    }

    [Fact]
    public async Task Unresolve_EmptyStates_IsBadRequest()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));

        var result = await DuplicatesEndpoints.Unresolve(
            new DuplicateUnresolveRequest([]), db, CancellationToken.None);

        AssertStatus(result, 400);
    }

    [Fact]
    public async Task Undismiss_RestoresActiveLinks_RemovesCreatedLinks_AndRestoresFlags()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));
        var a = CreateSong(1, "/a/track.flac");
        var b = CreateSong(2, "/b/track.mp3");
        b.MarkAsDuplicate(1, DuplicateFlagOwner.Detection);
        var c = CreateSong(3, "/c/other.mp3");
        c.MarkAsDuplicate(99, DuplicateFlagOwner.Detection);
        db.Songs.AddRange(a, b, c);
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = Owner,
            SongIdLow = 1,
            SongIdHigh = 2,
            Status = DuplicateLinkStatus.Active,
            Confidence = DuplicateConfidence.Confirmed,
            Reasons = DuplicateMatchReason.ExactFingerprint,
            DetectedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var dismissResult = await DuplicatesEndpoints.Dismiss(
            new DuplicateDismissRequest([a.Id, b.Id, c.Id]), db, new StubCurrentUser(Owner), CancellationToken.None);
        AssertStatus(dismissResult, 200);

        var payload = ((Microsoft.AspNetCore.Http.IValueHttpResult)dismissResult).Value!;
        var restoredActiveLinks = (DuplicateLinkPair[])payload.GetType().GetProperty("RestoredActiveLinks")!.GetValue(payload)!;
        var removeCreatedLinks = (DuplicateLinkPair[])payload.GetType().GetProperty("RemoveCreatedLinks")!.GetValue(payload)!;
        var previousSongStates = (DuplicateSongStateSnapshot[])payload.GetType().GetProperty("PreviousSongStates")!.GetValue(payload)!;

        Assert.Single(restoredActiveLinks);
        Assert.Equal(2, removeCreatedLinks.Length);
        Assert.Single(previousSongStates);

        var undismissResult = await DuplicatesEndpoints.Undismiss(
            new DuplicateUndismissRequest(restoredActiveLinks, removeCreatedLinks, previousSongStates),
            db,
            CancellationToken.None);
        AssertStatus(undismissResult, 200);

        var links = await db.SongDuplicateLinks.ToListAsync();
        var activeLink = Assert.Single(links);
        Assert.Equal(a.Id, activeLink.SongIdLow);
        Assert.Equal(b.Id, activeLink.SongIdHigh);
        Assert.Equal(DuplicateLinkStatus.Active, activeLink.Status);
        Assert.Null(activeLink.DismissedAtUtc);

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[0].IsDuplicate);
        Assert.True(songs[1].IsDuplicate);
        Assert.Equal(a.Id, songs[1].DuplicateOfId);
        Assert.True(songs[2].IsDuplicate);
        Assert.Equal(99, songs[2].DuplicateOfId);
    }

    [Fact]
    public async Task Undismiss_EmptyPayload_IsBadRequest()
    {
        var options = CreateOptions();
        await using var db = new MusicHoarderDbContext(options, new StubCurrentUser(Owner));

        var result = await DuplicatesEndpoints.Undismiss(
            new DuplicateUndismissRequest([], [], []), db, CancellationToken.None);

        AssertStatus(result, 400);
    }

    private static void AssertStatus(Microsoft.AspNetCore.Http.IResult result, int expected)
    {
        var status = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(result);
        Assert.Equal(expected, status.StatusCode);
    }

    private static DbContextOptions CreateOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

    private static SongMetadata CreateSong(int id, string sourcePath, Guid? owner = null) => new()
    {
        OwnerUserId = owner ?? Owner,
        SourcePath = sourcePath,
        FileName = Path.GetFileName(sourcePath),
        Extension = Path.GetExtension(sourcePath),
        FileSizeBytes = 1_000_000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Test Artist",
        Title = "Test Track",
    };

    private sealed class StubCurrentUser(Guid userId) : ICurrentUserAccessor
    {
        public CurrentUser? User { get; } = new(userId, "owner@test", UserRole.Admin, "Owner");
        public Guid UserId => userId;
    }
}
