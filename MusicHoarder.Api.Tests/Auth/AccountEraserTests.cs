using System.Data.Common;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playback;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Scrobbling;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Endpoints;
using MusicHoarder.Api.Tests.Enrichment;
using MusicHoarder.Api.Tests.Persistence;
using Npgsql;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>
/// Deleting an account's data: that all of it goes, that nobody else's does, that work already running cannot
/// bring any of it back, and who may be deleted by whom.
/// </summary>
public sealed class AccountEraserTests : IAsyncLifetime
{
    private static readonly DateTime When = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static CurrentUser Admin => TestCurrentUserAccessor.OwnerUser;
    private static CurrentUser Alice => TestChat.Member(TestUsers.FriendId, "Alice");
    private static CurrentUser Bob => TestChat.Member(TestUsers.SecondFriendId, "Bob");

    private PostgresTestDatabase _pg = null!;
    private ServiceProvider _services = null!;
    private AuthService _auth = null!;
    private PlaybackCoordinator _playback = null!;
    private readonly ChatHub _chat = new();

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.ServerConnectionString)) return;
        _pg = await PostgresTestDatabase.CreateAsync();
        _services = new ServiceCollection().AddScoped(_ => _pg.NewContext()).BuildServiceProvider();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        _auth = new AuthService(
            scopes,
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new TestHostEnvironment(),
            Settings,
            NullLogger<AuthService>.Instance);
        _playback = new PlaybackCoordinator(
            new EfPlaybackSessionStore(scopes), TimeProvider.System, NullLogger<PlaybackCoordinator>.Instance);
        await using var db = _pg.NewContext();
        db.Users.AddRange(Row(Alice), Row(Bob));
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_pg is null) return;
        await _services.DisposeAsync();
        await _pg.DisposeAsync();
    }

    // ── What goes and what stays ────────────────────────────────────────────────────────────

    [PostgresFact]
    public async Task Every_erased_table_loses_the_accounts_rows_and_keeps_everyone_elses()
    {
        await FillEveryTableAsync(Alice.Id, 1);
        await FillEveryTableAsync(Bob.Id, 2);
        var before = await CountsAsync();
        Assert.All(before, row => Assert.Equal((1, 1), (row.Value.Alice, row.Value.Bob)));

        Assert.Equal(AccountEraseResult.Erased, (await EraseAsync(Alice.Id)).Result);

        var erased = AccountEraser.Erased.Select(t => t.Name).ToHashSet();
        foreach (var (entity, (alice, bob)) in await CountsAsync())
        {
            Assert.True(bob == 1, $"{entity} lost another account's row");
            Assert.True(alice == 0 || !erased.Contains(entity), $"{entity} still has the deleted account's row");
        }
    }

    [PostgresFact]
    public async Task What_stays_holds_nothing_personal()
    {
        int song, bobsSong;
        await using (var db = _pg.NewContext())
        {
            var mine = Song(Alice.Id, "Mine");
            (mine.LikedAtUtc, mine.PlayCount, mine.LastPlayedAtUtc, mine.LikeLastSyncedValue) = (When, 7, When, true);
            var theirs = Song(Bob.Id, "Theirs");
            (theirs.LikedAtUtc, theirs.PlayCount) = (When, 2);
            db.Songs.AddRange(mine, theirs);
            await db.SaveChangesAsync();
            (song, bobsSong) = (mine.Id, theirs.Id);
            db.SongReports.Add(new SongReport
            {
                OwnerUserId = Alice.Id, SongId = song, Note = "my words", CreatedAtUtc = When,
                RequestedTitle = "my request", RequestedArtist = "my request", RequestedAlbum = "my request", SourceUrl = "https://my.request",
            });
            Chat(db, Alice.Id, Bob.Id, (Alice.Id, "from Alice"), (Bob.Id, "from Bob"));
            Chat(db, Alice.Id, Admin.Id, (Alice.Id, "only Alice wrote here"));
            var user = await db.Users.SingleAsync(u => u.Id == Alice.Id);
            (user.PasswordHash, user.LastLoginAtUtc, user.DeletionRequestedAtUtc) = ("hash", When, When);
            await db.SaveChangesAsync();
            (await db.ChatMessages.SingleAsync(m => m.Text == "from Bob")).ReplyToMessageId =
                (await db.ChatMessages.SingleAsync(m => m.Text == "from Alice")).Id;
            await db.SaveChangesAsync();
        }

        var outcome = await EraseAsync(Alice.Id, requested: true);

        Assert.Equal("alice@test.local", outcome.Email);
        await using var after = _pg.NewContext();
        var kept = await after.Songs.SingleAsync(s => s.Id == song);
        Assert.NotNull(kept.DeletedAtUtc);
        Assert.Equal((null, 0, null, null), (kept.LikedAtUtc, kept.PlayCount, kept.LastPlayedAtUtc, kept.LikeLastSyncedValue));
        var report = await after.SongReports.SingleAsync();
        Assert.Equal(song, report.SongId);
        Assert.All([report.Note, report.RequestedTitle, report.RequestedArtist, report.RequestedAlbum, report.SourceUrl], Assert.Null);
        var bobs = await after.Songs.SingleAsync(s => s.Id == bobsSong);
        Assert.Equal((null, 2), (bobs.DeletedAtUtc, bobs.PlayCount));

        Assert.Equal("from Bob", (await after.ChatMessages.SingleAsync()).Text);
        Assert.Equal(2, await after.ChatParticipants.CountAsync());
        Assert.Null((await after.ChatParticipants.SingleAsync(p => p.UserId == Alice.Id)).LastReadAtUtc);

        var row = await after.Users.SingleAsync(u => u.Id == Alice.Id);
        Assert.Equal((AccountEraser.DeletedName, true, UserRole.Member), (row.DisplayName, row.IsDisabled, row.Role));
        Assert.Equal((null, null, null), (row.PasswordHash, row.LastLoginAtUtc, row.DeletionRequestedAtUtc));
        Assert.DoesNotContain("alice", row.Email + row.EmailNormalized, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task A_finished_download_without_a_song_yet_does_not_become_the_library_owners()
    {
        await using (var db = _pg.NewContext())
        {
            db.AudioAssets.Add(new AudioAsset
            {
                Sha256 = new string('a', 64), StoragePath = "/srv/store/a.flac", SizeBytes = 1, Container = "flac",
                CreatedAtUtc = When, LastReferencedAtUtc = When,
            });
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Alice.Id, Title = "T", Artist = "A", Status = WishlistItemStatus.Downloading,
                DownloadedFilePath = "/srv/store/a.flac", CreatedAtUtc = When, UpdatedAtUtc = When,
            });
            await db.SaveChangesAsync();
        }

        await EraseAsync(Alice.Id);

        await using var after = _pg.NewContext();
        await AssertHeldByAliceAsync(after, "/srv/store/a.flac");
    }

    [PostgresFact]
    public async Task A_file_the_library_owner_downloaded_too_is_left_for_their_scan()
    {
        await using (var db = _pg.NewContext())
        {
            db.AudioAssets.Add(new AudioAsset
            {
                Sha256 = new string('a', 64), StoragePath = "/srv/store/a.flac", SizeBytes = 1, Container = "flac",
                CreatedAtUtc = When, LastReferencedAtUtc = When,
            });
            db.WishlistItems.AddRange(new[] { Alice.Id, TestUsers.OwnerId }.Select(id => new WishlistItem
            {
                OwnerUserId = id, Title = "T", Artist = "A", Status = WishlistItemStatus.Downloading,
                DownloadedFilePath = "/srv/store/a.flac", CreatedAtUtc = When, UpdatedAtUtc = When,
            }));
            await db.SaveChangesAsync();
        }

        await EraseAsync(Alice.Id);

        await using var after = _pg.NewContext();
        Assert.Empty(await after.Songs.ToListAsync());
    }

    [PostgresFact]
    public async Task A_download_that_finishes_while_the_deletion_runs_does_not_become_the_library_owners()
    {
        await using var worker = _pg.NewContext();
        var item = new WishlistItem
        {
            OwnerUserId = Alice.Id, Title = "T", Artist = "A", Status = WishlistItemStatus.Downloading, CreatedAtUtc = When, UpdatedAtUtc = When,
        };
        worker.WishlistItems.Add(item);
        await worker.SaveChangesAsync();
        await using var tx = await worker.Database.BeginTransactionAsync();
        item.DownloadedFilePath = "/srv/store/a.flac";
        worker.AudioAssets.Add(new AudioAsset
        {
            Sha256 = new string('a', 64), StoragePath = "/srv/store/a.flac", SizeBytes = 1, Container = "flac",
            CreatedAtUtc = When, LastReferencedAtUtc = When,
        });
        await worker.SaveChangesAsync();

        var erasing = Task.Run(() => EraseAsync(Alice.Id));
        await Task.Delay(300);
        Assert.False(erasing.IsCompleted);
        await tx.CommitAsync();

        Assert.Equal(AccountEraseResult.Erased, (await erasing).Result);
        await using var after = _pg.NewContext();
        Assert.Empty(await after.WishlistItems.ToListAsync());
        await AssertHeldByAliceAsync(after, "/srv/store/a.flac");
    }

    [PostgresFact]
    public async Task A_finished_download_leaves_what_a_worker_is_writing_to_the_stored_file_alone()
    {
        await using var worker = _pg.NewContext();
        var asset = new AudioAsset
        {
            Sha256 = new string('a', 64), StoragePath = "/srv/store/a.flac", SizeBytes = 1, Container = "flac",
            CreatedAtUtc = When, LastReferencedAtUtc = When,
        };
        worker.AudioAssets.Add(asset);
        worker.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Alice.Id, Title = "T", Artist = "A", Status = WishlistItemStatus.Downloading,
            DownloadedFilePath = "/srv/store/a.flac", CreatedAtUtc = When, UpdatedAtUtc = When,
        });
        await worker.SaveChangesAsync();
        await using var tx = await worker.Database.BeginTransactionAsync();
        asset.LeftPaths = ["/srv/music/other.flac"];
        await worker.SaveChangesAsync();

        // It does not wait for the worker's row either, so the two cannot end up waiting for each other.
        await EraseAsync(Alice.Id).WaitAsync(TimeSpan.FromSeconds(20));
        await tx.CommitAsync();

        await using var after = _pg.NewContext();
        Assert.Equal(["/srv/music/other.flac"], (await after.AudioAssets.SingleAsync()).LeftPaths!);
        await AssertHeldByAliceAsync(after, "/srv/store/a.flac");
    }

    [PostgresFact]
    public async Task Rows_that_link_two_accounts_go_whichever_of_them_is_deleted()
    {
        await using (var db = _pg.NewContext())
        {
            Chat(db, Alice.Id, Bob.Id, (Bob.Id, "for everyone"), (Bob.Id, "for Alice only"));
            db.LibraryShareGrants.AddRange(
                Grant(Bob.Id, Alice.Id), Grant(Admin.Id, Alice.Id), Grant(Admin.Id, Bob.Id));
            // Accepted by Alice, but sent to another address than the one she has now.
            db.Invites.AddRange(Invited("old@test.local", Alice.Id, 1), Invited("bob@test.local", Bob.Id, 2));
            await db.SaveChangesAsync();
            await db.ChatMessages.Where(m => m.Text == "for Alice only")
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.VisibleToUserId, Alice.Id));
        }

        await EraseAsync(Alice.Id);

        await using var after = _pg.NewContext();
        Assert.Equal("for everyone", (await after.ChatMessages.SingleAsync()).Text);
        var grant = await after.LibraryShareGrants.SingleAsync();
        Assert.Equal((Admin.Id, Bob.Id), (grant.OwnerUserId, grant.GranteeUserId));
        Assert.Equal(Bob.Id, (await after.Invites.SingleAsync()).ConsumedByUserId);

        static LibraryShareGrant Grant(Guid owner, Guid grantee) => new()
        {
            OwnerUserId = owner, GranteeUserId = grantee, Scope = ShareGrantScope.Library, CreatedAtUtc = When,
        };
        static Invite Invited(string email, Guid acceptedBy, byte token) => new()
        {
            Id = Guid.NewGuid(), CreatedByUserId = Admin.Id, Email = email, EmailNormalized = User.Normalize(email), TokenHash = [token],
            CreatedAtUtc = When, ExpiresAtUtc = When.AddDays(7), ConsumedAtUtc = When, ConsumedByUserId = acceptedBy,
        };
    }

    // ── Twice, and after a crash ────────────────────────────────────────────────────────────

    [PostgresFact]
    public async Task A_second_run_does_nothing_and_a_later_invite_makes_a_new_empty_account()
    {
        await EraseAsync(Alice.Id);
        await using var db = _pg.NewContext();
        var first = await db.Users.AsNoTracking().SingleAsync(u => u.Id == Alice.Id);

        var again = await EraseAsync(Alice.Id);

        Assert.Equal((AccountEraseResult.AlreadyErased, null), (again.Result, again.Email));
        Assert.Equal(first.DeletedAtUtc, (await db.Users.AsNoTracking().SingleAsync(u => u.Id == Alice.Id)).DeletedAtUtc);

        var invite = await _auth.CreateOrRotateInviteAsync(Admin.Id, "alice@test.local", default);
        var session = await _auth.AcceptInviteAsync(invite!.RawToken, null, null, default);
        Assert.NotEqual(Alice.Id, session!.UserId);
        Assert.Equal("alice@test.local", (await db.Users.AsNoTracking().SingleAsync(u => u.Id == session.UserId)).Email);
    }

    [PostgresFact]
    public async Task An_invite_from_before_does_not_open_anything_afterwards()
    {
        var invite = await _auth.CreateOrRotateInviteAsync(Admin.Id, "alice@test.local", default);

        await EraseAsync(Alice.Id);

        Assert.Null(await _auth.AcceptInviteAsync(invite!.RawToken, null, null, default));
    }

    [PostgresFact]
    public async Task A_crash_halfway_leaves_the_account_whole_and_the_next_run_finishes()
    {
        await using (var db = _pg.NewContext())
        {
            db.ListeningEvents.Add(Played(Alice.Id));
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => EraseAsync(Alice.Id, interceptor: new FailOn("UPDATE \"Songs\"")));

        await using (var db = _pg.NewContext())
        {
            Assert.Equal(1, await db.ListeningEvents.CountAsync());
            Assert.Equal("alice@test.local", (await db.Users.SingleAsync(u => u.Id == Alice.Id)).Email);
        }
        Assert.Equal(AccountEraseResult.Erased, (await EraseAsync(Alice.Id)).Result);
        await using var after = _pg.NewContext();
        Assert.Empty(await after.ListeningEvents.ToListAsync());
    }

    // ── Work that was already running ───────────────────────────────────────────────────────

    [PostgresFact]
    public async Task A_row_saved_while_the_deletion_waits_for_it_goes_too()
    {
        await using var writer = _pg.NewContext();
        await using var tx = await writer.Database.BeginTransactionAsync();
        writer.ListeningEvents.Add(Played(Alice.Id));
        await writer.SaveChangesAsync();

        var erasing = Task.Run(() => EraseAsync(Alice.Id));
        await Task.Delay(300);
        Assert.False(erasing.IsCompleted);
        await tx.CommitAsync();

        Assert.Equal(AccountEraseResult.Erased, (await erasing).Result);
        await using var after = _pg.NewContext();
        Assert.Empty(await after.ListeningEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task A_row_added_while_the_deletion_runs_waits_for_it_and_is_dropped()
    {
        var reached = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        var erasing = Task.Run(() => EraseAsync(Alice.Id, interceptor: new PauseOn("UPDATE \"Songs\"", reached, go.Task)));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var writer = _pg.NewContext();
        writer.ListeningEvents.Add(Played(Alice.Id));
        var saving = Task.Run(() => writer.SaveChangesAsync());
        await Task.Delay(300);
        Assert.False(saving.IsCompleted);
        go.SetResult();

        Assert.Equal(AccountEraseResult.Erased, (await erasing).Result);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => saving);
        await using var after = _pg.NewContext();
        Assert.Empty(await after.ListeningEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task A_worker_holding_the_accounts_rows_cannot_bring_them_back()
    {
        await using var worker = _pg.NewContext();
        var song = Song(Alice.Id, "Mine");
        worker.Songs.Add(song);
        await worker.SaveChangesAsync();
        Chat(worker, Alice.Id, Bob.Id, (Bob.Id, "from Bob"));
        await worker.SaveChangesAsync();
        var user = await worker.Users.SingleAsync(u => u.Id == Alice.Id);
        var part = await worker.ChatParticipants.SingleAsync(p => p.UserId == Alice.Id);

        await EraseAsync(Alice.Id);

        (song.LikedAtUtc, song.PlayCount, song.Genre) = (When, 1, "Written by the worker");
        part.LastReadAtUtc = When.AddDays(1);
        (user.IsDisabled, user.DisplayName, user.LastLoginAtUtc) = (false, "Alice again", When);
        await worker.SaveChangesAsync();
        await worker.Songs.Where(s => s.Id == song.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.DeletedAtUtc, (DateTime?)null)
            .SetProperty(x => x.LastPlayedAtUtc, When)
            .SetProperty(x => x.LikeLastSyncedValue, true)
            .SetProperty(x => x.LikeLastSyncedTarget, "target"));

        await using var after = _pg.NewContext();
        var kept = await after.Songs.SingleAsync();
        Assert.NotNull(kept.DeletedAtUtc);
        Assert.Equal((null, 0, "Written by the worker"), (kept.LikedAtUtc, kept.PlayCount, kept.Genre));
        Assert.Equal((null, null, null), (kept.LastPlayedAtUtc, kept.LikeLastSyncedValue, kept.LikeLastSyncedTarget));
        Assert.Null((await after.ChatParticipants.SingleAsync(p => p.UserId == Alice.Id)).LastReadAtUtc);
        var row = await after.Users.SingleAsync(u => u.Id == Alice.Id);
        Assert.Equal((true, AccountEraser.DeletedName, null), (row.IsDisabled, row.DisplayName, row.LastLoginAtUtc));
    }

    [PostgresFact]
    public async Task Scrobbles_of_the_others_are_recorded_when_an_account_goes_during_the_delivery()
    {
        await using (var db = _pg.NewContext())
        {
            foreach (var user in new[] { Alice, Bob })
            {
                db.UserScrobbleSettings.Add(new UserScrobbleSettings { OwnerUserId = user.Id, ListenBrainzToken = user.DisplayName });
                db.ScrobbleOutboxItems.Add(new ScrobbleOutboxItem
                {
                    UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 1, Title = "T", Artist = "A", PlayedAtUtc = When,
                    Status = ScrobbleDeliveryStatus.Pending, NextAttemptAtUtc = When, CreatedAtUtc = When,
                });
            }
            await db.SaveChangesAsync();
        }

        await using (var db = _pg.NewContext())
            await new ScrobbleOutboxProcessor(
                    db, null!, new DeletingListenBrainz("Alice", () => EraseAsync(Alice.Id)), NullLogger<ScrobbleOutboxProcessor>.Instance)
                .ProcessDueBatchAsync(When);

        await using var after = _pg.NewContext();
        var item = await after.ScrobbleOutboxItems.SingleAsync();
        Assert.Equal((Bob.Id, ScrobbleDeliveryStatus.Delivered), (item.UserId, item.Status));
    }

    [PostgresTheory]
    [InlineData("INSERT INTO \"ChatConversations\"", false)]
    [InlineData("INSERT INTO \"ChatMessages\"", false)]
    [InlineData("INSERT INTO \"ChatMessages\"", true)]
    public async Task A_message_to_several_people_reaches_the_others_when_one_is_deleted_meanwhile(string during, bool known)
    {
        await using (var db = _pg.NewContext())
        {
            if (known) Chat(db, Admin.Id, Alice.Id);
            await db.SaveChangesAsync();
        }
        var queue = new RecordingNotificationQueue();

        await using (var db = _pg.NewContext(null, new RunOnceBefore(during, () => EraseAsync(Alice.Id))))
        {
            var outcome = await TestChat.Service(db, queue: queue).SendToPeopleAsync(
                Admin, new SendToPeopleRequest([Alice.Id, Bob.Id], "hello", null, null, null), default);
            Assert.Null(outcome.Error);
            Assert.Single(outcome.Value!.Messages);
        }

        Assert.Single(queue.Enqueued);
        await using var after = _pg.NewContext();
        var sent = await after.ChatMessages.SingleAsync();
        Assert.Equal(ChatConversation.DirectKeyFor(Admin.Id, Bob.Id), (await after.ChatConversations.SingleAsync(c => c.Id == sent.ConversationId)).DirectKey);
        Assert.Equal(1, await after.ChatConversations.CountAsync());
    }

    [PostgresFact]
    public async Task A_message_whose_only_recipient_is_deleted_meanwhile_is_refused()
    {
        await using var db = _pg.NewContext(null, new RunOnceBefore("INSERT INTO \"ChatConversations\"", () => EraseAsync(Alice.Id)));

        var outcome = await TestChat.Service(db).SendToPeopleAsync(
            Admin, new SendToPeopleRequest([Alice.Id], "hello", null, null, null), default);

        Assert.Equal("recipient_unavailable", outcome.Error?.Code);
    }

    [PostgresFact]
    public async Task A_removed_song_of_a_living_account_can_still_come_back()
    {
        await using var db = _pg.NewContext();
        var song = Song(Bob.Id, "Theirs");
        song.DeletedAtUtc = When;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        (song.DeletedAtUtc, song.LikedAtUtc, song.PlayCount) = (null, When, 3);
        await db.SaveChangesAsync();

        await using var after = _pg.NewContext();
        var back = await after.Songs.SingleAsync();
        Assert.Equal((null, When, 3), (back.DeletedAtUtc, back.LikedAtUtc, back.PlayCount));
    }

    [PostgresFact]
    public async Task A_playback_write_of_several_accounts_saves_the_others_and_not_the_deleted_one()
    {
        var store = new EfPlaybackSessionStore(_services.GetRequiredService<IServiceScopeFactory>());
        await EraseAsync(Alice.Id);

        await store.SaveAsync([Session(Alice.Id), Session(Bob.Id)], default);

        await using var after = _pg.NewContext();
        Assert.Equal(Bob.Id, (await after.PlaybackSessions.SingleAsync()).OwnerUserId);
    }

    // ── Access ends ─────────────────────────────────────────────────────────────────────────

    [PostgresFact]
    public async Task Sessions_and_open_streams_end_at_once()
    {
        var (alices, bobs) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = _pg.NewContext())
        {
            db.Sessions.AddRange(SignedIn(alices, Alice.Id), SignedIn(bobs, Bob.Id));
            await db.SaveChangesAsync();
        }
        Assert.NotNull(await _auth.ResolveSessionAsync(alices, default));
        await using var alicesStream = Stream(Alice.Id);
        await using var bobsStream = Stream(Bob.Id);
        Assert.True(await alicesStream.MoveNextAsync());
        Assert.True(await bobsStream.MoveNextAsync());

        await EraseAsync(Alice.Id);

        Assert.Null(await _auth.ResolveSessionAsync(alices, default));
        Assert.NotNull(await _auth.ResolveSessionAsync(bobs, default));
        Assert.False(await alicesStream.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        _chat.Publish(Bob.Id, new ChatStreamEvent(ChatEventTypes.Read, new { }));
        Assert.True(await bobsStream.MoveNextAsync());
        Assert.Equal(ChatEventTypes.Read, bobsStream.Current.EventType);

        IAsyncEnumerator<System.Net.ServerSentEvents.SseItem<string>> Stream(Guid userId) => ChatEndpoints.StreamEventsAsync(
            _chat, userId, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), _ => Task.FromResult(true), default, default).GetAsyncEnumerator();
    }

    [PostgresFact]
    public async Task A_phone_learns_which_of_its_accounts_are_deleted_and_nothing_about_the_others()
    {
        await EraseAsync(Alice.Id);
        await using (var db = _pg.NewContext())
            await db.Users.Where(u => u.Id == Bob.Id).ExecuteUpdateAsync(set => set.SetProperty(u => u.IsDisabled, true));
        var unknown = Guid.NewGuid();

        Assert.Equal([Alice.Id], (await AskAsync(Alice.Id, Bob.Id, Admin.Id, unknown))!);
        // Removed, in use and never there: one and the same answer.
        Assert.Empty((await AskAsync(Bob.Id))!);
        Assert.Empty((await AskAsync(Admin.Id))!);
        Assert.Empty((await AskAsync(unknown))!);
        Assert.Empty((await AskAsync())!);
        Assert.Null(await AskAsync([.. Enumerable.Range(0, 21).Select(_ => Alice.Id)]));

        async Task<Guid[]?> AskAsync(params Guid[] ids)
        {
            await using var db = _pg.NewContext();
            var result = await AuthEndpoints.GetDeletedAccounts(ids, db, new DefaultHttpContext(), default);
            if (Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode != StatusCodes.Status200OK) return null;
            var body = Assert.IsAssignableFrom<IValueHttpResult>(result).Value!;
            return [.. (IEnumerable<Guid>)body.GetType().GetProperty("accountIds")!.GetValue(body)!];
        }
    }

    [PostgresFact]
    public async Task Share_links_and_shared_libraries_stop_working()
    {
        await using (var db = _pg.NewContext())
        {
            var song = Song(Alice.Id, "Mine");
            db.Songs.Add(song);
            await db.SaveChangesAsync();
            db.SongShares.Add(new SongShare { OwnerUserId = Alice.Id, SongId = song.Id, Token = "tok", CreatedAtUtc = When });
            db.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = Alice.Id, GranteeUserId = Bob.Id, Scope = ShareGrantScope.Library, CreatedAtUtc = When,
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(StatusCodes.Status200OK, await OpenShareAsync());

        await EraseAsync(Alice.Id);

        Assert.Equal(StatusCodes.Status404NotFound, await OpenShareAsync());
        await using var after = _pg.NewContext();
        Assert.Empty(await after.LibraryShareGrants.ToListAsync());

        async Task<int> OpenShareAsync() =>
            (await RouteHarness.SendAsync(Bob, "GET", "/api/share/tok", s => s.AddScoped(_ => _pg.NewContextFor(Bob)))).Status;
    }

    // ── Who may delete whom ─────────────────────────────────────────────────────────────────

    [PostgresFact]
    public async Task The_protected_accounts_are_refused()
    {
        await PromoteAsync(Bob.Id);

        Assert.Equal("cannot_delete_own_account", (await EraseAsync(Bob.Id, by: Bob.Id)).Reason);
        Assert.Equal("library_owner", (await EraseAsync(TestUsers.OwnerId, by: Bob.Id)).Reason);
        Assert.Equal("demo_account", (await EraseAsync(TestUsers.DemoId)).Reason);
        Assert.Equal(AccountEraseResult.NotFound, (await EraseAsync(Guid.NewGuid())).Result);
        Assert.Equal(AccountEraseResult.RequestWithdrawn, (await EraseAsync(Alice.Id, requested: true)).Result);
        // Bob is demoted while his click is on its way.
        await using (var db = _pg.NewContext())
            await db.Users.Where(u => u.Id == Bob.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.Member));
        Assert.Equal("not_admin", (await EraseAsync(Alice.Id, by: Bob.Id)).Reason);
        // Bob is demoted while his click is on its way: the administrator he picked is then the last one.
        await PromoteAsync(Alice.Id);
        await using (var db = _pg.NewContext())
            await db.Users.Where(u => u.Id == Bob.Id || u.Id == TestUsers.OwnerId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.Member));
        Assert.Equal("last_admin", (await EraseAsync(Alice.Id, by: Bob.Id)).Reason);

        await using var after = _pg.NewContext();
        Assert.False(await after.Users.AnyAsync(u => u.DeletedAtUtc != null));
    }

    [PostgresFact]
    public async Task Two_administrators_deleting_each_other_leave_one()
    {
        await PromoteAsync(Alice.Id);
        await PromoteAsync(Bob.Id);

        var outcomes = await Task.WhenAll(
            Task.Run(() => TryEraseAsync(Alice.Id, Bob.Id)), Task.Run(() => TryEraseAsync(Bob.Id, Alice.Id)));

        Assert.Single(outcomes, o => o == AccountEraseResult.Erased);
        await using var after = _pg.NewContext();
        Assert.Equal(1, await after.Users.CountAsync(u => u.DeletedAtUtc != null));

        // Without the retrying connection production has, Postgres ends one of two that wait for each other.
        async Task<AccountEraseResult?> TryEraseAsync(Guid target, Guid by)
        {
            try { return (await EraseAsync(target, by)).Result; }
            catch (Exception ex) when (ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected }) { return null; }
        }
    }

    [PostgresFact]
    public async Task Only_an_administrator_reaches_the_route()
    {
        foreach (var caller in new[] { Bob, TestCurrentUserAccessor.DemoUser })
        {
            Assert.Equal(StatusCodes.Status403Forbidden, (await PostAsync(caller, new RecordingSender())).Status);
            // The route's own rule as well, not only the write guards before it.
            Assert.Equal(StatusCodes.Status403Forbidden, (await RouteHarness.EndpointAsync(caller, "POST", ErasePath)).Status);
        }
        var anonymous = new DefaultHttpContext { Request = { Method = "POST", Path = ErasePath } };
        await new RequireAuthMiddleware(_ => throw new InvalidOperationException("let through"))
            .InvokeAsync(anonymous, new TestCurrentUserAccessor());
        Assert.Equal(StatusCodes.Status401Unauthorized, anonymous.Response.StatusCode);
        await using var db = _pg.NewContext();
        Assert.Null((await db.Users.SingleAsync(u => u.Id == Alice.Id)).DeletedAtUtc);
    }

    [PostgresFact]
    public async Task The_person_is_told_once_at_the_address_they_had()
    {
        var sender = new RecordingSender();

        var first = await PostAsync(Admin, sender);
        var second = await PostAsync(Admin, sender);

        Assert.True(first.Body!.Value.GetProperty("emailSent").GetBoolean());
        Assert.True(second.Body!.Value.GetProperty("alreadyDeleted").GetBoolean());
        Assert.Equal(["alice@test.local"], sender.Sent);
        await using var db = _pg.NewContext();
        var people = await RouteHarness.SendAsync(Admin, "GET", "/api/people", s => s.AddScoped(_ => _pg.NewContextFor(Admin)));
        Assert.Equal([Bob.Id], people.Body!.Value.EnumerateArray().Select(p => p.GetProperty("id").GetGuid()));
    }

    [PostgresFact]
    public async Task A_failed_email_leaves_the_deletion_standing_and_the_address_out_of_the_log()
    {
        var log = new RecordingLog();

        var outcome = await PostAsync(Admin, new RecordingSender { Fails = true }, log);

        Assert.Equal((StatusCodes.Status200OK, false), (outcome.Status, outcome.Body!.Value.GetProperty("emailSent").GetBoolean()));
        await using var db = _pg.NewContext();
        Assert.NotNull((await db.Users.SingleAsync(u => u.Id == Alice.Id)).DeletedAtUtc);
        Assert.Contains(Alice.Id.ToString(), log.Text.ToString());
        Assert.DoesNotContain("alice@", log.Text.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task The_covers_of_their_playlists_leave_the_disk_and_nobody_elses_do()
    {
        var folder = Directory.CreateTempSubdirectory("erase-covers").FullName;
        try
        {
            var store = new PlaylistCoverStore(folder, NullLogger<PlaylistCoverStore>.Instance);
            string theirs = Path.Combine(folder, "theirs.jpg"), other = Path.Combine(folder, "other.jpg");
            await File.WriteAllBytesAsync(theirs, [1]);
            await File.WriteAllBytesAsync(other, [1]);
            await using var db = _pg.NewContext();
            var now = DateTime.UtcNow;
            db.Playlists.AddRange(
                new Playlist { OwnerUserId = Alice.Id, Name = "a", CoverImagePath = theirs, CreatedAtUtc = now, UpdatedAtUtc = now },
                new Playlist { OwnerUserId = Admin.Id, Name = "b", CoverImagePath = other, CreatedAtUtc = now, UpdatedAtUtc = now });
            await db.SaveChangesAsync();

            await new AccountEraser(db, _auth, _playback, _chat, TimeProvider.System, store)
                .EraseAsync(Alice.Id, Admin.Id, requested: false, default);

            Assert.False(File.Exists(theirs));
            Assert.True(File.Exists(other));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────

    private static string ErasePath => $"/api/people/{TestUsers.FriendId}/erase";

    private static MutableOptionsMonitor<AuthOptions> Settings { get; } = new(new AuthOptions
    {
        OwnerEmail = "owner@test.local", DemoUserEmail = "demo@test.local", SessionLifetimeDays = 30,
    });

    private async Task<AccountEraseOutcome> EraseAsync(
        Guid target, Guid? by = null, bool requested = false, IInterceptor? interceptor = null)
    {
        await using var db = interceptor is null ? _pg.NewContext() : _pg.NewContext(null, interceptor);
        return await new AccountEraser(db, _auth, _playback, _chat, TimeProvider.System)
            .EraseAsync(target, by ?? Admin.Id, requested, default);
    }

    private Task<RouteOutcome> PostAsync(CurrentUser caller, RecordingSender sender, ILoggerProvider? log = null) =>
        RouteHarness.SendAsync(caller, "POST", ErasePath, services =>
        {
            services.AddScoped(_ => _pg.NewContextFor(caller));
            services.AddSingleton<IAuthService>(_auth);
            services.AddSingleton(_playback);
            services.AddSingleton(_chat);
            services.AddScoped<AccountEraser>();
            services.AddSingleton<IMagicLinkSender>(sender);
            if (log is not null) services.AddLogging(b => b.AddProvider(log));
        });

    private async Task PromoteAsync(Guid userId)
    {
        await using var db = _pg.NewContext();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.Admin));
    }

    /// <summary>The scan makes nobody's song of a file that a removed song of another account is at.</summary>
    private static async Task AssertHeldByAliceAsync(MusicHoarderDbContext db, string path)
    {
        var song = await db.Songs.SingleAsync();
        Assert.Equal((Alice.Id, path), (song.OwnerUserId, song.SourcePath));
        Assert.NotNull(song.DeletedAtUtc);
        Assert.Equal((null, null), (song.Title, song.Artist));
    }

    /// <summary>One row for <paramref name="userId"/> in every table with an account's id, foreign keys aside.</summary>
    private async Task FillEveryTableAsync(Guid userId, int number)
    {
        await using var db = _pg.NewContext();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET session_replication_role = replica");
        foreach (var entity in db.Model.GetEntityTypes().Where(e => DeletedAccountGuard.AccountIds(e).Count > 0))
        {
            var ids = DeletedAccountGuard.AccountIds(entity).Select(p => p.GetColumnName()).ToHashSet();
            var columns = await db.Database.SqlQuery<ColumnInfo>(
                $"""
                SELECT column_name AS "Name", data_type AS "Type", coalesce(character_maximum_length, 40) AS "Length",
                       column_default IS NOT NULL AS "HasDefault"
                FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = {entity.GetTableName()}
                  AND is_generated = 'NEVER' AND is_identity = 'NO'
                """).ToListAsync();
            var needed = entity.GetProperties().Where(p => !p.IsNullable).Select(p => p.GetColumnName()).ToHashSet();
            if (entity.ClrType == typeof(SongShare)) needed.Add(nameof(SongShare.SongId));
            var chosen = columns.Where(c => ids.Contains(c.Name) || (needed.Contains(c.Name) && !c.HasDefault)).ToList();
            var values = chosen.Select(c => ids.Contains(c.Name) ? $"'{userId}'"
                : entity.ClrType == typeof(SongShare) && c.Name == nameof(SongShare.Scope) ? $"{(int)ShareScope.Song}"
                : c.Type switch
                {
                    "uuid" => "gen_random_uuid()",
                    "boolean" => "false",
                    "bytea" => "decode(replace(gen_random_uuid()::text, '-', ''), 'hex')",
                    "timestamp with time zone" => "now() + interval '1 day'",
                    "date" => "current_date",
                    "json" or "jsonb" => "'{}'",
                    "ARRAY" => "'{}'",
                    "text" or "character varying" => $"left(gen_random_uuid()::text, {c.Length})",
                    _ => $"{number}",
                });
#pragma warning disable EF1002 // Names and values come from the schema and this test.
            await db.Database.ExecuteSqlRawAsync(
                $"INSERT INTO \"{entity.GetTableName()}\" ({string.Join(", ", chosen.Select(c => $"\"{c.Name}\""))}) VALUES ({string.Join(", ", values).Replace("{", "{{").Replace("}", "}}")})");
#pragma warning restore EF1002
        }
        await db.Database.ExecuteSqlRawAsync("SET session_replication_role = origin");
    }

    private sealed record ColumnInfo(string Name, string Type, int Length, bool HasDefault);

    /// <summary>Rows per entity that name each account in its first account column.</summary>
    private async Task<Dictionary<string, (int Alice, int Bob)>> CountsAsync()
    {
        await using var db = _pg.NewContext();
        var counts = new Dictionary<string, (int, int)>();
        foreach (var entity in db.Model.GetEntityTypes().Where(e => DeletedAccountGuard.AccountIds(e).Count > 0))
            counts[entity.ClrType.Name] = (await CountAsync(entity, Alice.Id), await CountAsync(entity, Bob.Id));
        return counts;

        async Task<int> CountAsync(Microsoft.EntityFrameworkCore.Metadata.IEntityType entity, Guid userId)
        {
            var any = string.Join(" OR ", DeletedAccountGuard.AccountIds(entity).Select(p => $"\"{p.GetColumnName()}\" = '{userId}'"));
#pragma warning disable EF1002
            return await db.Database.SqlQueryRaw<int>($"SELECT count(*)::int AS \"Value\" FROM \"{entity.GetTableName()}\" WHERE {any}").SingleAsync();
#pragma warning restore EF1002
        }
    }

    private static User Row(CurrentUser user) => TestChat.UserRow(user.Id, user.Email, user.Role, user.DisplayName);

    private static ListeningEvent Played(Guid userId) => new() { UserId = userId, SongId = 1, PlayedAtUtc = When, Title = "T" };

    private static Session SignedIn(Guid id, Guid userId) => new()
    {
        Id = id, UserId = userId, IssuedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
    };

    private static PlaybackSessionRecord Session(Guid userId) =>
        new(userId, 1, [1], 0, 0, null, false, 1, null, false, "T", null, null, null, null, 1, When);

    private static void Chat(MusicHoarderDbContext db, Guid a, Guid b, params (Guid Sender, string Text)[] messages) =>
        db.ChatConversations.Add(new ChatConversation
        {
            Id = Guid.NewGuid(),
            DirectKey = ChatConversation.DirectKeyFor(a, b),
            CreatedAtUtc = When,
            LastMessageAtUtc = When,
            Participants =
            [
                new ChatParticipant { UserId = a, JoinedAtUtc = When, LastReadAtUtc = When },
                new ChatParticipant { UserId = b, JoinedAtUtc = When, LastReadAtUtc = When },
            ],
            Messages = [.. messages.Select(m => new ChatMessage { SenderUserId = m.Sender, Text = m.Text, CreatedAtUtc = When })],
        });

    private static SongMetadata Song(Guid owner, string title) => new()
    {
        OwnerUserId = owner,
        Title = title,
        SourcePath = $"/srv/music/{title}.flac",
        FileName = $"{title}.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = When,
        IndexedAtUtc = When,
    };

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "MusicHoarder.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class RecordingSender : IMagicLinkSender
    {
        public List<string> Sent { get; } = [];
        public bool Fails { get; init; }
        public bool IsConsoleFallback => false;

        public Task<LinkDelivery> SendAsync(User user, string magicLinkUrl, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<LinkDelivery> SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<LinkDelivery> SendAccountDeletedAsync(Guid userId, string email, CancellationToken ct = default)
        {
            if (Fails) throw new InvalidOperationException($"no mailbox {email}");
            Sent.Add(email);
            return Task.FromResult(LinkDelivery.Email);
        }
    }

    private sealed class RecordingLog : ILoggerProvider, ILogger
    {
        public StringBuilder Text { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format) =>
            Text.AppendLine(format(state, ex)).AppendLine(ex?.ToString());
        public void Dispose() { }
    }

    /// <summary>Accepts every scrobble, and runs <paramref name="onSend"/> while <paramref name="token"/>'s are on their way.</summary>
    private sealed class DeletingListenBrainz(string token, Func<Task> onSend) : IListenBrainzScrobbleClient
    {
        public async Task<ScrobbleDeliveryOutcome> ScrobbleBatchAsync(
            string baseUrl, string sender, IReadOnlyList<ScrobbleSubmission> submissions, CancellationToken ct)
        {
            if (sender == token) await onSend();
            return ScrobbleDeliveryOutcome.Ok();
        }

        public Task<ScrobbleConnectionTestResult> ValidateTokenAsync(string baseUrl, string sender, CancellationToken ct) => throw new NotSupportedException();
        public Task<ScrobbleDeliveryOutcome> UpdateNowPlayingAsync(string baseUrl, string sender, ScrobbleTrackPayload track, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>Stands in for the process dying at one statement.</summary>
    private sealed class FailOn(string sql) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default) =>
            command.CommandText.Contains(sql) ? throw new InvalidOperationException("crashed") : ValueTask.FromResult(result);
    }

    private sealed class PauseOn(string sql, TaskCompletionSource reached, Task go) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains(sql))
            {
                reached.TrySetResult();
                await go;
            }
            return result;
        }
    }
}
