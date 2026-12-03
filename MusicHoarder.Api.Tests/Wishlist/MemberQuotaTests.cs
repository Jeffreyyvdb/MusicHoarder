using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Artists;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Wishlist;

/// <summary>
/// What a member who may download can ask of the instance: a request past their outstanding quota is
/// refused or left for later, a follow past theirs is refused, and an admin is never limited.
/// </summary>
public sealed class MemberQuotaTests
{
    private static readonly Guid Member = TestUsers.FriendId;
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static readonly CurrentUser MemberUser =
        new(Member, "member@test.local", UserRole.Member, "Member", Capability.DownloadMusic | Capability.TrackListening);

    [Fact]
    public async Task A_member_at_their_request_limit_is_refused_a_new_track_with_a_problem_naming_the_limit()
    {
        await using var db = ArtistTestKit.NewContext();
        db.WishlistItems.AddRange(Item(Member, "a"), Item(Member, "b", WishlistItemStatus.Downloading));
        await db.SaveChangesAsync();

        var result = await Import(db, MemberUser, "3135556", limit: 2);

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        Assert.Equal(MemberQuotas.RequestQuotaExceeded, problem.ProblemDetails.Extensions["errorCode"]);
        Assert.Equal((2, 2), ((int?)problem.ProblemDetails.Extensions["limit"], (int?)problem.ProblemDetails.Extensions["used"]));
        Assert.False(string.IsNullOrWhiteSpace(problem.ProblemDetails.Detail));
        Assert.Equal(2, await db.WishlistItems.CountAsync());
    }

    [Fact]
    public async Task A_member_at_their_limit_may_ask_again_for_a_track_already_waiting()
    {
        await using var db = ArtistTestKit.NewContext();
        db.WishlistItems.Add(Item(Member, "a", deezerId: "3135556"));
        await db.SaveChangesAsync();

        var result = await Import(db, MemberUser, "3135556", limit: 1);

        Assert.Equal(StatusCodes.Status202Accepted, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task An_admin_past_the_member_limit_still_adds_tracks()
    {
        await using var db = ArtistTestKit.NewContext();
        db.WishlistItems.AddRange(Item(WellKnownUsers.OwnerId, "a"), Item(WellKnownUsers.OwnerId, "b"));
        await db.SaveChangesAsync();

        var result = await Import(db, TestCurrentUserAccessor.OwnerUser, "3135556", limit: 1);

        Assert.Equal(StatusCodes.Status202Accepted, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(3, await db.WishlistItems.CountAsync());
    }

    [Fact]
    public async Task Retrying_a_failed_request_at_the_limit_is_refused_and_leaves_it_failed()
    {
        await using var db = ArtistTestKit.NewContext();
        var parked = Item(Member, "gone", WishlistItemStatus.NotFound);
        db.WishlistItems.AddRange(Item(Member, "a"), parked);
        await db.SaveChangesAsync();

        var result = await WishlistEndpoints.RetryItem(
            parked.Id, db, new TestCurrentUserAccessor(MemberUser), new JobManager(), Limits(requests: 1), default);

        Assert.Equal(MemberQuotas.RequestQuotaExceeded, Assert.IsType<ProblemHttpResult>(result).ProblemDetails.Extensions["errorCode"]);
        Assert.Equal(WishlistItemStatus.NotFound, (await db.WishlistItems.SingleAsync(w => w.Id == parked.Id)).Status);
    }

    [Fact]
    public async Task Retrying_a_download_the_worker_finishes_meanwhile_never_takes_the_member_past_their_limit()
    {
        var downloading = Item(Member, "downloading", WishlistItemStatus.Downloading);

        var outstanding = await OutstandingAfterARequeueRacingTheWorkerAsync(downloading, (db, id) =>
            WishlistEndpoints.RetryItem(id, db, new TestCurrentUserAccessor(MemberUser), new JobManager(), Limits(requests: 2), default));

        Assert.Equal(2, outstanding);
    }

    [Fact]
    public async Task Importing_again_a_track_the_worker_finishes_meanwhile_never_takes_the_member_past_their_limit()
    {
        var downloading = Item(Member, "downloading", WishlistItemStatus.Downloading, deezerId: "3135556");

        var outstanding = await OutstandingAfterARequeueRacingTheWorkerAsync(downloading, (db, _) =>
            Import(db, MemberUser, "3135556", limit: 2));

        Assert.Equal(2, outstanding);
    }

    [Fact]
    public async Task Get_discography_queues_what_the_quota_has_room_for_and_reports_the_rest()
    {
        await using var db = ArtistTestKit.NewContext();
        var stale = Item(Member, "Intro", WishlistItemStatus.NotFound);
        stale.Origin = WishlistItemOrigin.ArtistRequest;
        stale.Album = "Discovery";
        db.WishlistItems.AddRange(Item(Member, "elsewhere"), stale);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["d"] = ArtistTestKit.Album("d", "Discovery", "Daft Punk", "Intro", "One", "Two", "Three");
        var options = ArtistTestKit.EnricherOptions(o => o.MemberMaxOutstandingRequests = 3);

        var result = await ArtistDiscographyEndpoints.Acquire(
            new ArtistDiscographyEndpoints.AcquireRequest("Daft Punk", [new("d", ["d"], "album")]),
            ArtistTestKit.Queuer(db, deezer, options), db, new TestCurrentUserAccessor(MemberUser), new JobManager(),
            Microsoft.Extensions.Options.Options.Create(options), default);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        var release = Assert.Single(Value<AcquireBody>(result).Results);
        // One slot was in use: the requeued Intro and one new track take the other two.
        Assert.Equal((1, 1, 2), (release.Requeued, release.Queued, release.Capped));
        Assert.Equal(3, await db.WishlistItems.CountAsync(WishlistDownloadProcessor.IsOutstanding));
    }

    [Fact]
    public async Task Two_get_album_requests_at_once_queue_no_more_than_the_members_quota_between_them()
    {
        var name = Guid.NewGuid().ToString("N");
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["a"] = ArtistTestKit.Album("a", "Homework", "Daft Punk", "Revolution 909", "Da Funk");
        deezer.Albums["b"] = ArtistTestKit.Album("b", "Discovery", "Daft Punk", "One More Time", "Aerodynamic");
        // Both requests are past reading the room before either saves anything.
        var arrived = 0;
        var bothReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deezer.BeforeAlbumRead = () =>
        {
            if (Interlocked.Increment(ref arrived) == 2) bothReading.SetResult();
            return bothReading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        var options = ArtistTestKit.EnricherOptions(o => o.MemberMaxOutstandingRequests = 2);

        async Task Acquire(string id)
        {
            await using var db = SharedContext(name);
            await ArtistDiscographyEndpoints.Acquire(
                new ArtistDiscographyEndpoints.AcquireRequest("Daft Punk", [new(id, [id], "album")]),
                ArtistTestKit.Queuer(db, deezer, options), db, new TestCurrentUserAccessor(MemberUser), new JobManager(),
                Microsoft.Extensions.Options.Options.Create(options), default);
        }

        await Task.WhenAll(Task.Run(() => Acquire("a")), Task.Run(() => Acquire("b")));

        await using var check = SharedContext(name);
        Assert.Equal(2, await check.WishlistItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task The_library_owner_is_never_limited_on_a_request_whatever_their_role()
    {
        await using var db = ArtistTestKit.NewContext();
        db.WishlistItems.AddRange(Item(WellKnownUsers.OwnerId, "a"), Item(WellKnownUsers.OwnerId, "b"));
        await db.SaveChangesAsync();
        var libraryOwner = new CurrentUser(
            WellKnownUsers.OwnerId, "owner@test.local", UserRole.Member, "Owner", Capability.DownloadMusic);

        var result = await Import(db, libraryOwner, "3135556", limit: 1);

        Assert.Equal(StatusCodes.Status202Accepted, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task A_followed_release_finished_over_several_checks_gets_no_more_tracks_than_one_check_would()
    {
        await using var db = ArtistTestKit.NewContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var follow = new FollowedArtist
        {
            OwnerUserId = Member, DeezerArtistId = "27", Name = "Daft Punk", ArtistKey = "daft punk",
            FollowedAtUtc = Now.AddDays(-30),
        };
        db.FollowedArtists.Add(follow);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        deezer.ArtistReleases["27"] = [];
        var options = ArtistTestKit.EnricherOptions(o =>
        {
            o.MemberMaxOutstandingRequests = 2;
            o.ArtistMonitorMaxTracksPerRelease = 3;
        });
        var sweep = new ArtistMonitorSweep(
            db, deezer, ArtistTestKit.Queuer(db, deezer, options), new ArtistTestKit.RecordingNotifier(),
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<ArtistMonitorSweep>.Instance);
        await sweep.CheckAsync(follow.Id, Now.AddDays(-30), default);
        deezer.ArtistReleases["27"]!.Add(ArtistTestKit.Release("n", "New Album", date: "2026-11-30"));
        deezer.Albums["n"] = ArtistTestKit.Album("n", "New Album", "Daft Punk", "One", "Two", "Three", "Four", "Five");

        await sweep.CheckAsync(follow.Id, Now, default);
        await db.WishlistItems.ForEachAsync(w => w.Status = WishlistItemStatus.Downloaded);
        await db.SaveChangesAsync();
        await sweep.CheckAsync(follow.Id, Now.AddDays(1), default);

        Assert.Equal(3, await db.WishlistItems.CountAsync());
        Assert.Equal(FollowedReleaseDecision.Queued, (await db.FollowedArtistReleases.SingleAsync(r => r.DeezerAlbumId == "n")).Decision);
    }

    [Fact]
    public async Task A_followed_release_queued_in_part_keeps_its_track_limit_after_the_member_removes_finished_requests()
    {
        await using var db = ArtistTestKit.NewContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var follow = new FollowedArtist
        {
            OwnerUserId = Member, DeezerArtistId = "27", Name = "Daft Punk", ArtistKey = "daft punk",
            FollowedAtUtc = Now.AddDays(-30),
        };
        db.FollowedArtists.Add(follow);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        deezer.ArtistReleases["27"] = [];
        var options = ArtistTestKit.EnricherOptions(o =>
        {
            o.MemberMaxOutstandingRequests = 2;
            o.ArtistMonitorMaxTracksPerRelease = 3;
        });
        var sweep = new ArtistMonitorSweep(
            db, deezer, ArtistTestKit.Queuer(db, deezer, options), new ArtistTestKit.RecordingNotifier(),
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<ArtistMonitorSweep>.Instance);
        await sweep.CheckAsync(follow.Id, Now.AddDays(-30), default);
        deezer.ArtistReleases["27"]!.Add(ArtistTestKit.Release("n", "New Album", date: "2026-11-30"));
        deezer.Albums["n"] = ArtistTestKit.Album("n", "New Album", "Daft Punk", "One", "Two", "Three", "Four", "Five");
        await sweep.CheckAsync(follow.Id, Now, default);

        // Both downloaded into the member's library, and the finished requests removed.
        foreach (var (title, track) in new[] { ("One", 1), ("Two", 2) })
        {
            var song = ArtistTestKit.Song(title, "New Album", track: track);
            song.OwnerUserId = Member;
            db.Songs.Add(song);
        }
        db.WishlistItems.RemoveRange(db.WishlistItems);
        await db.SaveChangesAsync();
        await sweep.CheckAsync(follow.Id, Now.AddDays(1), default);

        Assert.Equal(["Three"], await db.WishlistItems.Select(w => w.Title).ToListAsync());
        var release = await db.FollowedArtistReleases.SingleAsync(r => r.DeezerAlbumId == "n");
        Assert.Equal((FollowedReleaseDecision.Queued, 3), (release.Decision, release.TracksQueued));
    }

    [Fact]
    public async Task Two_follows_at_once_one_short_of_the_members_limit_follow_only_one_artist()
    {
        var name = Guid.NewGuid().ToString("N");
        await using (var seed = SharedContext(name))
        {
            seed.FollowedArtists.Add(new FollowedArtist
            {
                OwnerUserId = Member, DeezerArtistId = "27", Name = "Daft Punk", ArtistKey = "daft punk", FollowedAtUtc = Now,
            });
            await seed.SaveChangesAsync();
        }
        var deezer = new FakeDeezerCatalogService();
        deezer.ArtistSearchResults.AddRange([new DeezerArtistCandidate("Justice", null, "1"), new DeezerArtistCandidate("Air", null, "2")]);
        // Both follows are past counting before either saves.
        var arrived = 0;
        var bothReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deezer.BeforeArtistRead = () =>
        {
            if (Interlocked.Increment(ref arrived) == 2) bothReading.SetResult();
            return bothReading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        var options = Microsoft.Extensions.Options.Options.Create(ArtistTestKit.EnricherOptions(o => o.MemberMaxFollowedArtists = 2));

        async Task<IResult> Follow(string id)
        {
            await using var db = SharedContext(name);
            var monitor = new ArtistMonitorSweep(
                db, deezer, ArtistTestKit.Queuer(db, deezer, options.Value), new ArtistTestKit.RecordingNotifier(),
                options, NullLogger<ArtistMonitorSweep>.Instance);
            var discography = new ArtistDiscographyService(
                db, deezer, new ArtistCatalogResolver(db, deezer, options, NullLogger<ArtistCatalogResolver>.Instance),
                new TestCurrentUserAccessor(MemberUser), options);
            return await ArtistDiscographyEndpoints.Follow(
                new ArtistDiscographyEndpoints.FollowRequest(id, null, null, null),
                db, deezer, monitor, discography, new TestCurrentUserAccessor(MemberUser),
                new KnownArtistIndex(), new ArtistImagePrefetcher(), options, default);
        }

        var results = await Task.WhenAll(Task.Run(() => Follow("1")), Task.Run(() => Follow("2")));

        Assert.Single(results.OfType<ProblemHttpResult>());
        await using var check = SharedContext(name);
        Assert.Equal(2, await check.FollowedArtists.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task A_member_at_their_follow_limit_is_refused_another_artist()
    {
        await using var db = ArtistTestKit.NewContext();
        db.FollowedArtists.Add(new FollowedArtist
        {
            OwnerUserId = Member, DeezerArtistId = "27", Name = "Daft Punk", ArtistKey = "daft punk", FollowedAtUtc = Now,
        });
        await db.SaveChangesAsync();

        // The refusal comes before the catalog, the monitor or the portrait index is asked anything.
        var result = await ArtistDiscographyEndpoints.Follow(
            new ArtistDiscographyEndpoints.FollowRequest("99", "Justice", null, null),
            db, null!, null!, null!, new TestCurrentUserAccessor(MemberUser), null!, null!,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { MemberMaxFollowedArtists = 1 }), default);

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        Assert.Equal(MemberQuotas.FollowQuotaExceeded, problem.ProblemDetails.Extensions["errorCode"]);
        Assert.Equal(1, await db.FollowedArtists.CountAsync());
    }

    [Fact]
    public async Task A_new_release_past_a_members_quota_is_queued_in_part_and_finished_once_requests_have_downloaded()
    {
        await using var db = ArtistTestKit.NewContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        var follow = new FollowedArtist
        {
            OwnerUserId = Member, DeezerArtistId = "27", Name = "Daft Punk", ArtistKey = "daft punk",
            FollowedAtUtc = Now.AddDays(-30),
        };
        db.FollowedArtists.Add(follow);
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        deezer.ArtistReleases["27"] = [];
        var options = ArtistTestKit.EnricherOptions(o => o.MemberMaxOutstandingRequests = 2);
        var sweep = new ArtistMonitorSweep(
            db, deezer, ArtistTestKit.Queuer(db, deezer, options), new ArtistTestKit.RecordingNotifier(),
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<ArtistMonitorSweep>.Instance);
        await sweep.CheckAsync(follow.Id, Now.AddDays(-30), default);

        deezer.ArtistReleases["27"]!.Add(ArtistTestKit.Release("n", "New Album", date: "2026-11-30"));
        deezer.Albums["n"] = ArtistTestKit.Album("n", "New Album", "Daft Punk", "One", "Two", "Three");
        var first = await sweep.CheckAsync(follow.Id, Now, default);

        Assert.Equal((0, 2), (first.NewReleases, first.TracksQueued));
        var inPart = await db.FollowedArtistReleases.SingleAsync(r => r.DeezerAlbumId == "n");
        Assert.Equal((FollowedReleaseDecision.QueuedInPart, 2), (inPart.Decision, inPart.TracksQueued));

        await db.WishlistItems.ForEachAsync(w => w.Status = WishlistItemStatus.Downloaded);
        await db.SaveChangesAsync();
        var second = await sweep.CheckAsync(follow.Id, Now.AddDays(1), default);

        Assert.Equal((1, 1), (second.NewReleases, second.TracksQueued));
        var decided = await db.FollowedArtistReleases.SingleAsync(r => r.DeezerAlbumId == "n");
        Assert.Equal((FollowedReleaseDecision.Queued, 3), (decided.Decision, decided.TracksQueued));
        Assert.Equal(["One", "Three", "Two"], await db.WishlistItems.OrderBy(w => w.Title).Select(w => w.Title).ToListAsync());
    }

    [Fact]
    public async Task Quotas_never_apply_to_an_exempt_holder_or_a_limit_of_zero()
    {
        await using var db = ArtistTestKit.NewContext();
        db.WishlistItems.AddRange(Item(Member, "a"), Item(Member, "b"));
        await db.SaveChangesAsync();
        var tight = new MusicEnricherOptions { MemberMaxOutstandingRequests = 1, MemberMaxDownloadsPerDay = 1, MemberMaxFollowedArtists = 1 };
        var exempt = new QuotaHolder(Member, Exempt: true);
        var limited = new QuotaHolder(Member, Exempt: false);

        Assert.Equal(QuotaRoom.Unlimited, await MemberQuotas.RequestsAsync(db, tight, exempt, default));
        Assert.Equal(QuotaRoom.Unlimited, await MemberQuotas.DownloadsTodayAsync(db, tight, exempt, Now, default));
        Assert.Equal(QuotaRoom.Unlimited, await MemberQuotas.FollowsAsync(db, tight, exempt, default));
        Assert.Equal(QuotaRoom.Unlimited, await MemberQuotas.RequestsAsync(db, new MusicEnricherOptions { MemberMaxOutstandingRequests = 0 }, limited, default));
        Assert.True((await MemberQuotas.RequestsAsync(db, tight, limited, default)).IsFull);
    }

    // ── Postgres: every quota query as the server runs it ──

    [PostgresFact]
    public async Task Each_quota_counts_on_Postgres_what_it_promises()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var seed = database.NewContext())
        {
            seed.Users.AddRange(
                DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic),
                DownloadOwnersTests.Account(TestUsers.SecondFriendId, UserRole.Member, Capability.Administer));
            var retrying = Item(Member, "retrying", WishlistItemStatus.Failed);
            retrying.NextAttemptAtUtc = Now.AddHours(1);
            seed.WishlistItems.AddRange(
                Item(Member, "pending"),
                Item(Member, "downloading", WishlistItemStatus.Downloading),
                retrying,
                Item(Member, "parked", WishlistItemStatus.Failed),
                Item(Member, "missing", WishlistItemStatus.NotFound),
                Item(TestUsers.SecondFriendId, "someone else's"));
            var removedThisMorning = Song(Member, "this morning", Now.AddHours(-3));
            removedThisMorning.SoftDelete();
            seed.Songs.AddRange(
                removedThisMorning,
                Song(Member, "the day before", Now.AddHours(-25)),
                Song(TestUsers.SecondFriendId, "someone else's", Now.AddHours(-1)));
            seed.FollowedArtists.Add(new FollowedArtist
            {
                OwnerUserId = Member, DeezerArtistId = "27", Name = "Daft Punk", ArtistKey = "daft punk", FollowedAtUtc = Now,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = database.NewContext();
        var options = new MusicEnricherOptions { MemberMaxOutstandingRequests = 10, MemberMaxDownloadsPerDay = 10, MemberMaxFollowedArtists = 10 };
        var member = await QuotaHolder.OfAsync(db, Member, default);

        Assert.False(member.Exempt);
        Assert.True((await QuotaHolder.OfAsync(db, TestUsers.SecondFriendId, default)).Exempt);
        Assert.True((await QuotaHolder.OfAsync(db, WellKnownUsers.OwnerId, default)).Exempt);
        Assert.Equal(new QuotaRoom(10, 3), await MemberQuotas.RequestsAsync(db, options, member, default));
        Assert.Equal(new QuotaRoom(10, 1), await MemberQuotas.DownloadsTodayAsync(db, options, member, Now, default));
        Assert.Equal(new QuotaRoom(10, 1), await MemberQuotas.FollowsAsync(db, options, member, default));
    }

    [PostgresFact]
    public async Task Retry_all_gives_a_member_back_only_as_many_failed_requests_as_their_quota_has_room_for()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var seed = database.NewContext())
        {
            seed.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
            var fill = Item(Member, "fill", WishlistItemStatus.NotFound);
            fill.Origin = WishlistItemOrigin.AlbumCompletion;
            seed.WishlistItems.AddRange(
                Item(Member, "waiting"),
                Item(Member, "stuck", WishlistItemStatus.Downloading),
                fill,
                Item(Member, "asked", WishlistItemStatus.NotFound),
                Item(Member, "also asked", WishlistItemStatus.Failed));
            await seed.SaveChangesAsync();
        }

        await using (var db = database.NewContextFor(MemberUser))
        {
            var result = await WishlistEndpoints.RetryFailed(db, new TestCurrentUserAccessor(MemberUser), new JobManager(), Limits(requests: 3), default);

            Assert.Equal(new RetryBody(2, 2), Value<RetryBody>(result));
        }

        await using var check = database.NewContext();
        var pending = await check.WishlistItems.Where(w => w.Status == WishlistItemStatus.Pending).Select(w => w.Title).ToListAsync();
        // The stuck download comes back as it always has; of the three parked ones, the first the
        // downloader would claim.
        Assert.Equal(["asked", "stuck", "waiting"], pending.Order());
    }

    [PostgresFact]
    public async Task Retry_all_with_nothing_to_retry_leaves_the_worker_asleep_for_a_member()
    {
        Assert.False(await RetryAllWakesAsync(failed: 0, limit: 3));
        Assert.False(await RetryAllWakesAsync(failed: 0, limit: 0));
    }

    [PostgresFact]
    public async Task Retry_all_that_gives_back_a_request_wakes_the_worker_for_a_member()
    {
        Assert.True(await RetryAllWakesAsync(failed: 1, limit: 3));
        Assert.True(await RetryAllWakesAsync(failed: 1, limit: 0));
    }

    private static async Task<bool> RetryAllWakesAsync(int failed, int limit)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var seed = database.NewContext())
        {
            seed.WishlistItems.Add(Item(Member, "done", WishlistItemStatus.Downloaded));
            for (var i = 0; i < failed; i++)
                seed.WishlistItems.Add(Item(Member, $"failed {i}", WishlistItemStatus.Failed));
            await seed.SaveChangesAsync();
        }

        await using var db = database.NewContextFor(MemberUser);
        var jobs = new JobManager();
        await WishlistEndpoints.RetryFailed(db, new TestCurrentUserAccessor(MemberUser), jobs, Limits(requests: limit), default);
        return jobs.DownloadWakes.TryRead(out _);
    }

    [PostgresFact]
    public async Task Retry_all_answers_an_admin_exactly_as_it_did_before_quotas()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var seed = database.NewContext())
        {
            seed.WishlistItems.Add(Item(WellKnownUsers.OwnerId, "gone", WishlistItemStatus.NotFound));
            await seed.SaveChangesAsync();
        }

        await using var db = database.NewContextFor(TestCurrentUserAccessor.OwnerUser);
        var result = await WishlistEndpoints.RetryFailed(
            db, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser), new JobManager(), Limits(requests: 1), default);

        Assert.Equal("""{"reset":1}""", System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)result).Value));
    }

    [Fact]
    public async Task Retry_item_returns_404_when_the_item_is_deleted_before_admission_reloads_it()
    {
        var name = Guid.NewGuid().ToString("N");
        var item = Item(Member, "deleted-mid-flight", WishlistItemStatus.NotFound);
        await using (var seed = SharedContext(name))
        {
            seed.WishlistItems.Add(item);
            await seed.SaveChangesAsync();
        }

        // Hold the member's admission gate so we can delete the item after RetryItem reads it and
        // before ReloadAsync runs inside AdmitRequestsAsync.
        await using var gateDb = SharedContext(name);
        using var gate = await MemberQuotas.AdmitRequestsAsync(
            gateDb, Limits(requests: 2).Value, new QuotaHolder(Member, Exempt: false), default);

        await using var handlerDb = SharedContext(name);
        var retryTask = WishlistEndpoints.RetryItem(item.Id, handlerDb, new TestCurrentUserAccessor(MemberUser), new JobManager(), Limits(requests: 2), default);

        // Give RetryItem time to read the row and park on the admission lock, then delete the row.
        await Task.Delay(50);
        await using (var deleter = SharedContext(name))
        {
            deleter.WishlistItems.Remove(await deleter.WishlistItems.SingleAsync(w => w.Id == item.Id));
            await deleter.SaveChangesAsync();
        }
        gate.Dispose();

        var result = await retryTask;
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [PostgresFact]
    public async Task Retry_all_breaks_ties_by_newest_spotify_added_timestamp_first()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var older = Item(Member, "older", WishlistItemStatus.NotFound);
        older.SpotifyAddedAtUtc = Now.AddDays(-5);
        var newer = Item(Member, "newer", WishlistItemStatus.NotFound);
        newer.SpotifyAddedAtUtc = Now.AddDays(-1);
        await using (var seed = database.NewContext())
        {
            seed.WishlistItems.AddRange(older, newer);
            await seed.SaveChangesAsync();
        }

        await using (var db = database.NewContextFor(MemberUser))
        {
            var result = await WishlistEndpoints.RetryFailed(db, new TestCurrentUserAccessor(MemberUser), new JobManager(), Limits(requests: 1), default);
            Assert.Equal(new RetryBody(1, 1), Value<RetryBody>(result));
        }

        await using var check = database.NewContext();
        var requeued = await check.WishlistItems.SingleAsync(w => w.Status == WishlistItemStatus.Pending);
        Assert.Equal("newer", requeued.Title);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private sealed record AcquireBody(int Queued, int Capped, IReadOnlyList<ArtistDiscographyEndpoints.AcquireReleaseResult> Results);

    private sealed record RetryBody(int Reset, int LeftOut);

    private static Task<IResult> Import(MusicHoarderDbContext db, CurrentUser caller, string deezerId, int limit)
    {
        var deezer = new FakeDeezerCatalogService();
        deezer.TracksById[deezerId] = new DeezerCatalogTrack(deezerId, "Harder, Better, Faster, Stronger", "Daft Punk", "Discovery", 2001, 4, 224_000, "GBDUW0000059");
        return ImportEndpoints.ImportTrack(
            new ImportTrackRequest(Source: null, Title: null, Artist: null, Album: null, DurationMs: null, CoverUrl: null,
                SpotifyTrackId: null, Isrc: null, SourceUrl: null, DeezerTrackId: deezerId),
            db, new TestCurrentUserAccessor(caller), new JobManager(), deezer,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                EnableWishlistDownloads = true, DownloadDirectory = "/downloads", MemberMaxOutstandingRequests = limit,
            }),
            default);
    }

    /// <summary>
    /// Requeues <paramref name="downloading"/> beside one other waiting request at a limit of 2, while
    /// the worker finishes that download and another request tries for the slot it frees, all between
    /// the handler reading the row and saving it. Returns the member's outstanding requests after.
    /// </summary>
    private static async Task<int> OutstandingAfterARequeueRacingTheWorkerAsync(
        WishlistItem downloading, Func<MusicHoarderDbContext, int, Task<IResult>> requeue)
    {
        var name = Guid.NewGuid().ToString("N");
        await using (var seed = SharedContext(name))
        {
            seed.WishlistItems.AddRange(downloading, Item(Member, "waiting"));
            await seed.SaveChangesAsync();
        }
        var hold = new HoldFirstSave();
        await using var handlerDb = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name).AddInterceptors(hold).Options);

        var handler = requeue(handlerDb, downloading.Id);
        await hold.Saving.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using (var worker = SharedContext(name))
        {
            (await worker.WishlistItems.SingleAsync(w => w.Id == downloading.Id)).Status = WishlistItemStatus.Downloaded;
            await worker.SaveChangesAsync();
        }
        var another = Task.Run(async () =>
        {
            await using var db = SharedContext(name);
            using var admission = await MemberQuotas.AdmitRequestsAsync(
                db, Limits(requests: 2).Value, new QuotaHolder(Member, Exempt: false), default);
            if (admission.Room.IsFull) return;
            db.WishlistItems.Add(Item(Member, "another"));
            await db.SaveChangesAsync();
        });
        await Task.WhenAny(another, Task.Delay(TimeSpan.FromMilliseconds(500)));
        hold.Go.SetResult();
        await Task.WhenAll(handler, another);

        await using var check = SharedContext(name);
        return await check.WishlistItems.CountAsync(WishlistDownloadProcessor.IsOutstanding);
    }

    /// <summary>Holds a context's first save until <see cref="Go"/>, after saying it has reached it.</summary>
    private sealed class HoldFirstSave : SaveChangesInterceptor
    {
        public TaskCompletionSource Saving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Saving.TrySetResult())
                await Go.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    private static MusicHoarderDbContext SharedContext(string name) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(name).Options);

    private static Microsoft.Extensions.Options.IOptions<MusicEnricherOptions> Limits(int requests) =>
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { MemberMaxOutstandingRequests = requests });

    private static WishlistItem Item(
        Guid owner, string title, WishlistItemStatus status = WishlistItemStatus.Pending, string? deezerId = null) => new()
        {
            OwnerUserId = owner,
            Title = title,
            Artist = "Daft Punk",
            DeezerTrackId = deezerId,
            Status = status,
            CreatedAtUtc = Now,
            UpdatedAtUtc = Now,
        };

    private static SongMetadata Song(Guid owner, string title, DateTime indexedAt) => new()
    {
        OwnerUserId = owner,
        SourcePath = $"/content/{title}.opus",
        FileName = $"{title}.opus",
        Extension = ".opus",
        FileSizeBytes = 1,
        LastModifiedUtc = indexedAt,
        IndexedAtUtc = indexedAt,
        Title = title,
    };

    private static T Value<T>(IResult result) =>
        System.Text.Json.JsonSerializer.Deserialize<T>(
            System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)result).Value),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
}
