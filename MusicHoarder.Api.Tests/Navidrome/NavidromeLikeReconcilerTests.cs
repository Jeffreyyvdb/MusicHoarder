using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Navidrome;

public class NavidromeLikeReconcilerTests
{
    private const string SourceDir = "/music/source";
    private const string DestDir = "/music/destination";
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    // ── Push (MH → Navidrome) ────────────────────────────────────────────────

    [Fact]
    public async Task Push_LikedSong_NotYetStarred_StarsAndRecordsBase()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")] }; // exists in Navidrome, not starred
        await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.Contains("nav1", client.Starred);
        var song = await db.Songs.SingleAsync();
        Assert.True(song.LikeLastSyncedValue);
        Assert.Equal("nav1", song.NavidromeSongId);
    }

    [Fact]
    public async Task Push_UnlikedSong_StillStarred_Unstars()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: false, mergeBase: true)); // user just unliked in MH
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")], Starred = { "nav1" } };
        await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.DoesNotContain("nav1", client.Starred);
        Assert.False((await db.Songs.SingleAsync()).LikeLastSyncedValue);
    }

    [Fact]
    public async Task A_base_recorded_before_targets_existed_still_counts_on_the_first_sweep_after_the_upgrade()
    {
        await using var db = CreateDb();
        // Synced liked before the upgrade (no target column then), unliked in MH since.
        var song = Song(1, destRel: "A/Al/01.flac", liked: false, mergeBase: true);
        song.LikeLastSyncedTarget = null;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")], Starred = { "nav1" } };
        await Reconciler(db, client).ReconcileAllAsync(default);

        var updated = await db.Songs.SingleAsync();
        Assert.False(updated.IsLiked); // the unlike is pushed, not reversed by a pull
        Assert.DoesNotContain("nav1", client.Starred);
        Assert.Equal(DefaultTarget, updated.LikeLastSyncedTarget);
    }

    [Fact]
    public async Task A_pre_target_row_that_already_agrees_has_its_target_recorded()
    {
        await using var db = CreateDb();
        var song = Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: true);
        song.LikeLastSyncedTarget = null;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")], Starred = { "nav1" } };
        await Reconciler(db, client).ReconcileAllAsync(default);

        var updated = await db.Songs.SingleAsync();
        Assert.True(updated.IsLiked);
        Assert.Equal(DefaultTarget, updated.LikeLastSyncedTarget);
    }

    // ── Pull (Navidrome → MH) ────────────────────────────────────────────────

    [Fact]
    public async Task Pull_StarredInNavidrome_NotLikedInMh_LikesLocally()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: false, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")], Starred = { "nav1" } };
        await Reconciler(db, client).ReconcileAllAsync(default);

        var song = await db.Songs.SingleAsync();
        Assert.True(song.IsLiked);
        Assert.True(song.LikeLastSyncedValue);
        Assert.Empty(client.Ops); // pull is DB-only, no remote writes
    }

    [Fact]
    public async Task Pull_UnstarredInNavidrome_WasSyncedLiked_UnlikesLocally()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: true)); // agreed liked previously
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")] }; // no longer starred remotely
        await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.False((await db.Songs.SingleAsync()).IsLiked);
        Assert.Empty(client.Ops);
    }

    [Fact]
    public async Task Pull_MatchesBySourcePath_AcrossLibraries()
    {
        await using var db = CreateDb();
        // Enrichment reorganized the destination, but the source path is unchanged and equals the star's path.
        var song = Song(1, sourceRel: "Raw/loose file.mp3", destRel: "Clean/Album/01.flac", liked: false, mergeBase: null);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "Raw/loose file.mp3")], Starred = { "nav1" } };
        await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.True((await db.Songs.SingleAsync()).IsLiked);
    }

    // ── Agreement / no-op ────────────────────────────────────────────────────

    [Fact]
    public async Task Agreement_RecordsBase_WithoutRemoteWrites()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")], Starred = { "nav1" } };
        await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.Empty(client.Ops); // already in agreement
        Assert.True((await db.Songs.SingleAsync()).LikeLastSyncedValue); // base advanced from null → true
    }

    [Fact]
    public async Task LikedSong_WithNoNavidromeMatch_IsLeftPendingForRetry()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [] }; // track not in Navidrome yet
        await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.Empty(client.Ops);
        Assert.Null((await db.Songs.SingleAsync()).LikeLastSyncedValue); // base stays null → retried next sweep
    }

    [Fact]
    public async Task Push_StarsEveryLibraryCopyOfTheSameSong()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient
        {
            All = [Nav("copyA", "A/Al/01.flac"), Nav("copyB", "A/Al/01.flac")],
        };
        await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.Contains("copyA", client.Starred);
        Assert.Contains("copyB", client.Starred);
    }

    // ── Immediate single-song push ───────────────────────────────────────────

    [Fact]
    public async Task PushSongAsync_AppliesCurrentLikeToNavidrome()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")] };
        await Reconciler(db, client).PushSongAsync(1, default);

        Assert.Contains("nav1", client.Starred);
        Assert.True((await db.Songs.SingleAsync()).LikeLastSyncedValue);
    }

    [Fact]
    public async Task DisabledNavidrome_DoesNothing()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient { All = [Nav("nav1", "A/Al/01.flac")] };
        var reconciler = Reconciler(db, client, configured: false);
        await reconciler.ReconcileAllAsync(default);

        Assert.Empty(client.Ops);
        Assert.Equal(0, client.StarredCalls + client.SearchCalls);
    }

    // ── Account / server switch & mid-flight connection change (Finding 3) ───

    [Fact]
    public async Task Switching_navidrome_accounts_does_not_clear_local_likes_and_pushes_them_to_new_account()
    {
        await using var db = CreateDb();
        var song = Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: true, mergeTarget: "http://navidrome:4533|alice");
        song.NavidromeSongId = "old-alice-id";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        // Bob's account has no stars yet.
        var bobNav = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://navidrome:4533",
            Username = "bob",
            Password = "bob-pw",
        };
        var client = new FakeClient { All = [Nav("bob-nav1", "A/Al/01.flac")] };
        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            new StaticMonitor<NavidromeOptions>(bobNav),
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        await reconciler.ReconcileAllAsync(default);

        var updated = await db.Songs.SingleAsync();
        Assert.True(updated.IsLiked); // local like MUST NOT be removed
        Assert.Contains("bob-nav1", client.Starred);
        Assert.Equal("http://navidrome:4533|bob", updated.LikeLastSyncedTarget);
        Assert.Equal("bob-nav1", updated.NavidromeSongId);
    }

    [Fact]
    public async Task Mid_sweep_connection_change_aborts_without_committing_or_writing_to_new_server()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: false, mergeBase: null));
        db.Songs.Add(Song(2, destRel: "B/Bl/02.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var navMonitor = new MutableOptionsMonitor<NavidromeOptions>(new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
        });

        var client = new SwitchingFakeClient
        {
            All = [Nav("navA-1", "A/Al/01.flac"), Nav("navA-2", "B/Bl/02.flac")],
            Starred = { "navA-1" },
            OnGetStarred = () =>
            {
                // Admin switches Navidrome to Server B right as GetStarred returns.
                navMonitor.CurrentValue = new NavidromeOptions
                {
                    Enabled = true,
                    BaseUrl = "http://nav-b:4533",
                    Username = "bob",
                    Password = "pw-b",
                };
            },
        };

        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            navMonitor,
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        var summary = await reconciler.ReconcileAllAsync(default);

        Assert.False(summary.HasWork);
        Assert.Empty(client.StarredTargets); // never pushed navA IDs to navB
        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[0].IsLiked); // pulled star from navA was NOT committed
        Assert.Null(songs[0].LikeLastSyncedValue);
        Assert.Null(songs[1].LikeLastSyncedValue);
    }

    [Fact]
    public async Task Turning_Navidrome_off_mid_sweep_aborts_without_committing_or_writing()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: false, mergeBase: null));
        db.Songs.Add(Song(2, destRel: "B/Bl/02.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var on = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
        };
        var navMonitor = new MutableOptionsMonitor<NavidromeOptions>(on);
        var client = new SwitchingFakeClient
        {
            All = [Nav("navA-1", "A/Al/01.flac"), Nav("navA-2", "B/Bl/02.flac")],
            Starred = { "navA-1" },
            // Same server and account, switched off as the stars come back.
            OnGetStarred = () => navMonitor.CurrentValue = new NavidromeOptions
            {
                Enabled = false,
                BaseUrl = on.BaseUrl,
                Username = on.Username,
                Password = on.Password,
            },
        };

        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            navMonitor,
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        var summary = await reconciler.ReconcileAllAsync(default);

        Assert.False(summary.HasWork);
        Assert.Empty(client.StarredTargets);
        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[0].IsLiked);
        Assert.Null(songs[1].LikeLastSyncedValue);
    }

    [Fact]
    public async Task PushSongAsync_aborts_without_committing_or_writing_when_connection_switches_mid_search()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var navMonitor = new MutableOptionsMonitor<NavidromeOptions>(new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
        });

        var client = new SwitchingFakeClient
        {
            All = [Nav("navA-1", "A/Al/01.flac")],
            OnSearch = () =>
            {
                navMonitor.CurrentValue = new NavidromeOptions
                {
                    Enabled = true,
                    BaseUrl = "http://nav-b:4533",
                    Username = "bob",
                    Password = "pw-b",
                };
            },
        };

        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            navMonitor,
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        await reconciler.PushSongAsync(1, default);

        Assert.Empty(client.StarredTargets);
        var song = await db.Songs.SingleAsync();
        Assert.Null(song.LikeLastSyncedValue);
        Assert.Null(song.LikeLastSyncedTarget);
        Assert.Null(song.NavidromeSongId);
    }

    [Fact]
    public async Task PushSongAsync_aborts_without_committing_or_writing_when_Navidrome_turns_off_mid_search()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var on = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
        };
        var navMonitor = new MutableOptionsMonitor<NavidromeOptions>(on);
        var client = new SwitchingFakeClient
        {
            All = [Nav("navA-1", "A/Al/01.flac")],
            OnSearch = () => navMonitor.CurrentValue = new NavidromeOptions
            {
                Enabled = false,
                BaseUrl = on.BaseUrl,
                Username = on.Username,
                Password = on.Password,
            },
        };

        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            navMonitor,
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        await reconciler.PushSongAsync(1, default);

        Assert.Empty(client.StarredTargets);
        var song = await db.Songs.SingleAsync();
        Assert.Null(song.LikeLastSyncedValue);
        Assert.Null(song.LikeLastSyncedTarget);
        Assert.Null(song.NavidromeSongId);
    }

    [Fact]
    public async Task PushSongAsync_aborts_without_committing_when_connection_switches_mid_star()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var navMonitor = new MutableOptionsMonitor<NavidromeOptions>(new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
        });

        var client = new SwitchingFakeClient
        {
            All = [Nav("navA-1", "A/Al/01.flac")],
            OnStar = () =>
            {
                navMonitor.CurrentValue = new NavidromeOptions
                {
                    Enabled = true,
                    BaseUrl = "http://nav-b:4533",
                    Username = "bob",
                    Password = "pw-b",
                };
            },
        };

        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            navMonitor,
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        await reconciler.PushSongAsync(1, default);

        var song = await db.Songs.SingleAsync();
        Assert.Null(song.LikeLastSyncedValue);
        Assert.Null(song.LikeLastSyncedTarget);
        Assert.Null(song.NavidromeSongId);
    }

    // ── Batching, fallback isolation, and bounded search concurrency ─────────

    [Fact]
    public async Task Push_BatchesMultipleStarAndUnstarCallsIntoMinimalRoundTrips()
    {
        await using var db = CreateDb();
        var navSongs = new List<NavidromeSong>();
        var starred = new HashSet<string>();

        // 120 liked songs to star (3 chunks: 50 + 50 + 20)
        for (var i = 1; i <= 120; i++)
        {
            var rel = $"Star/{i:D3}.flac";
            db.Songs.Add(Song(i, destRel: rel, title: $"Star {i}", liked: true, mergeBase: null));
            navSongs.Add(Nav($"nav-s-{i}", rel));
        }

        // 65 unliked songs to unstar (2 chunks: 50 + 15)
        for (var i = 121; i <= 185; i++)
        {
            var rel = $"Unstar/{i:D3}.flac";
            db.Songs.Add(Song(i, destRel: rel, title: $"Unstar {i}", liked: false, mergeBase: true));
            navSongs.Add(Nav($"nav-u-{i}", rel));
            starred.Add($"nav-u-{i}");
        }

        await db.SaveChangesAsync();

        var client = new FakeClient { All = navSongs, Starred = starred };
        var summary = await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.Equal(120, summary.Starred);
        Assert.Equal(65, summary.Unstarred);
        Assert.Equal(3, client.StarBatchCalls);
        Assert.Equal(2, client.UnstarBatchCalls);
        Assert.Equal(0, client.SingleStarCalls);
        Assert.Equal(0, client.SingleUnstarCalls);

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        for (var i = 0; i < 120; i++)
        {
            Assert.True(songs[i].LikeLastSyncedValue);
            Assert.Equal($"nav-s-{i + 1}", songs[i].NavidromeSongId);
            Assert.Contains($"nav-s-{i + 1}", client.Starred);
        }
        for (var i = 120; i < 185; i++)
        {
            Assert.False(songs[i].LikeLastSyncedValue);
            Assert.DoesNotContain($"nav-u-{i + 1}", client.Starred);
        }
    }

    [Fact]
    public async Task BatchFailure_FallsBackToPerSongCalls_AdvancingValidAndKeepingFailedPending()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/01.flac", title: "S1", liked: true, mergeBase: null));
        db.Songs.Add(Song(2, destRel: "A/02.flac", title: "S2", liked: true, mergeBase: null));
        db.Songs.Add(Song(3, destRel: "A/03.flac", title: "S3", liked: true, mergeBase: null));
        db.Songs.Add(Song(4, destRel: "B/04.flac", title: "U1", liked: false, mergeBase: true));
        db.Songs.Add(Song(5, destRel: "B/05.flac", title: "U2", liked: false, mergeBase: true));
        await db.SaveChangesAsync();

        var client = new FakeClient
        {
            All =
            [
                Nav("nav1", "A/01.flac"),
                Nav("nav2-bad", "A/02.flac"),
                Nav("nav3", "A/03.flac"),
                Nav("nav4-bad", "B/04.flac"),
                Nav("nav5", "B/05.flac"),
            ],
            Starred = { "nav4-bad", "nav5" },
            FailingIds = { "nav2-bad", "nav4-bad" },
        };

        var summary = await Reconciler(db, client).ReconcileAllAsync(default);

        Assert.Equal(2, summary.Starred);
        Assert.Equal(1, summary.Unstarred);
        Assert.Equal(1, client.StarBatchCalls);
        Assert.Equal(1, client.UnstarBatchCalls);
        Assert.Equal(3, client.SingleStarCalls);
        Assert.Equal(2, client.SingleUnstarCalls);

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].LikeLastSyncedValue);
        Assert.Equal("nav1", songs[0].NavidromeSongId);
        Assert.Null(songs[1].LikeLastSyncedValue); // failed star stays pending
        Assert.Null(songs[1].NavidromeSongId);
        Assert.True(songs[2].LikeLastSyncedValue);
        Assert.Equal("nav3", songs[2].NavidromeSongId);

        Assert.True(songs[3].LikeLastSyncedValue); // failed unstar keeps mergeBase=true (pending)
        Assert.False(songs[4].LikeLastSyncedValue);
    }

    [Fact]
    public async Task Push_ResolvesSearchesWithBoundedConcurrency()
    {
        await using var db = CreateDb();
        var navSongs = new List<NavidromeSong>();
        for (var i = 1; i <= 20; i++)
        {
            var rel = $"Conc/{i:D2}.flac";
            db.Songs.Add(Song(i, destRel: rel, title: $"Song {i}", liked: true, mergeBase: null));
            navSongs.Add(Nav($"nav-{i}", rel));
        }
        await db.SaveChangesAsync();

        var client = new FakeClient
        {
            All = navSongs,
            SearchDelayMs = 25,
        };
        var nav = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://navidrome:4533",
            Username = "admin",
            Password = "pw",
            SearchConcurrency = 4,
        };
        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            new StaticMonitor<NavidromeOptions>(nav),
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        var summary = await reconciler.ReconcileAllAsync(default);

        Assert.Equal(20, summary.Starred);
        Assert.Equal(20, client.SearchCalls);
        Assert.True(client.MaxConcurrentSearches > 1, $"Expected concurrent searches > 1, got {client.MaxConcurrentSearches}");
        Assert.True(client.MaxConcurrentSearches <= 4, $"Expected concurrent searches <= 4, got {client.MaxConcurrentSearches}");
        Assert.Equal(1, client.StarBatchCalls);
    }

    [Fact]
    public async Task Mid_sweep_connection_change_during_concurrent_search_aborts_without_committing_or_starring()
    {
        await using var db = CreateDb();
        var navSongs = new List<NavidromeSong>();
        for (var i = 1; i <= 12; i++)
        {
            var rel = $"Abort/{i:D2}.flac";
            db.Songs.Add(Song(i, destRel: rel, title: $"Abort {i}", liked: true, mergeBase: null));
            navSongs.Add(Nav($"nav-{i}", rel));
        }
        await db.SaveChangesAsync();

        var navMonitor = new MutableOptionsMonitor<NavidromeOptions>(new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
            SearchConcurrency = 4,
        });

        var searchCount = 0;
        var client = new SwitchingFakeClient
        {
            All = navSongs,
            OnSearch = () =>
            {
                if (Interlocked.Increment(ref searchCount) == 2)
                {
                    navMonitor.CurrentValue = new NavidromeOptions
                    {
                        Enabled = true,
                        BaseUrl = "http://nav-b:4533",
                        Username = "bob",
                        Password = "pw-b",
                    };
                }
            },
        };

        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            navMonitor,
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        var summary = await reconciler.ReconcileAllAsync(default);

        Assert.False(summary.HasWork);
        Assert.Empty(client.StarredTargets);
        var songs = await db.Songs.ToListAsync();
        Assert.All(songs, s => Assert.Null(s.LikeLastSyncedValue));
    }

    [Fact]
    public async Task PushSongAsync_BatchesAllLibraryCopiesIntoSingleStarBatchCall()
    {
        await using var db = CreateDb();
        db.Songs.Add(Song(1, destRel: "A/Al/01.flac", liked: true, mergeBase: null));
        await db.SaveChangesAsync();

        var client = new FakeClient
        {
            All = [Nav("copyA", "A/Al/01.flac"), Nav("copyB", "A/Al/01.flac")],
        };
        await Reconciler(db, client).PushSongAsync(1, default);

        Assert.Equal(1, client.StarBatchCalls);
        Assert.Equal(0, client.SingleStarCalls);
        Assert.Contains("copyA", client.Starred);
        Assert.Contains("copyB", client.Starred);
        var song = await db.Songs.SingleAsync();
        Assert.True(song.LikeLastSyncedValue);
        Assert.Equal("copyA", song.NavidromeSongId);
    }

    [Fact]
    public async Task Switching_navidrome_accounts_clears_stale_NavidromeSongId_on_baseOnly_and_pull_rows()
    {
        await using var db = CreateDb();
        var baseOnlySong = Song(1, destRel: "A/01.flac", liked: false, mergeBase: false, mergeTarget: "http://navidrome:4533|alice");
        baseOnlySong.NavidromeSongId = "alice-1";
        var pullSong = Song(2, destRel: "A/02.flac", liked: false, mergeBase: false, mergeTarget: "http://navidrome:4533|alice");
        pullSong.NavidromeSongId = "alice-2";
        db.Songs.AddRange(baseOnlySong, pullSong);
        await db.SaveChangesAsync();

        var bobNav = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://navidrome:4533",
            Username = "bob",
            Password = "bob-pw",
        };
        var client = new FakeClient
        {
            All = [Nav("bob-1", "A/01.flac"), Nav("bob-2", "A/02.flac")],
            Starred = { "bob-2" },
        };
        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        var reconciler = new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            new StaticMonitor<NavidromeOptions>(bobNav),
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);

        await reconciler.ReconcileAllAsync(default);

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.Null(songs[0].NavidromeSongId);
        Assert.Equal("http://navidrome:4533|bob", songs[0].LikeLastSyncedTarget);
        Assert.True(songs[1].IsLiked);
        Assert.Null(songs[1].NavidromeSongId);
        Assert.Equal("http://navidrome:4533|bob", songs[1].LikeLastSyncedTarget);
    }

    private sealed class SwitchingFakeClient : INavidromeClient
    {
        public List<NavidromeSong> All { get; init; } = [];
        public HashSet<string> Starred { get; init; } = [];
        public List<string> StarredTargets { get; } = [];
        public Action? OnGetStarred { get; init; }
        public Action? OnSearch { get; init; }
        public Action? OnStar { get; init; }

        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<NavidromeSong>> GetStarredSongsAsync(CancellationToken ct)
        {
            OnGetStarred?.Invoke();
            return Task.FromResult<IReadOnlyList<NavidromeSong>>(All.Where(s => Starred.Contains(s.Id)).ToList());
        }
        public Task<IReadOnlyList<NavidromeSong>> SearchSongsAsync(string query, int limit, CancellationToken ct)
        {
            OnSearch?.Invoke();
            return Task.FromResult<IReadOnlyList<NavidromeSong>>(All);
        }
        public Task StarAsync(string songId, CancellationToken ct)
        {
            OnStar?.Invoke();
            lock (StarredTargets) StarredTargets.Add(songId);
            return Task.CompletedTask;
        }
        public Task UnstarAsync(string songId, CancellationToken ct) => Task.CompletedTask;
        public Task StarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct)
        {
            OnStar?.Invoke();
            lock (StarredTargets) StarredTargets.AddRange(songIds);
            return Task.CompletedTask;
        }
        public Task UnstarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct) => Task.CompletedTask;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static NavidromeLikeReconciler Reconciler(MusicHoarderDbContext db, FakeClient client, bool configured = true)
    {
        var nav = new NavidromeOptions
        {
            Enabled = configured,
            BaseUrl = configured ? "http://navidrome:4533" : "",
            Username = configured ? "admin" : "",
            Password = configured ? "pw" : "",
        };
        var enricher = new MusicEnricherOptions { SourceDirectory = SourceDir, DestinationDirectory = DestDir };
        return new NavidromeLikeReconciler(
            db, client, new OwnerLookupService(),
            new StaticMonitor<NavidromeOptions>(nav),
            new StaticMonitor<MusicEnricherOptions>(enricher),
            NullLogger<NavidromeLikeReconciler>.Instance);
    }

    private const string DefaultTarget = "http://navidrome:4533|admin";

    private static SongMetadata Song(
        int id, string? sourceRel = null, string? destRel = null, string? mbid = null,
        string? artist = "Artist", string? title = "Title", int? duration = 200,
        bool liked = false, bool? mergeBase = null, string? mergeTarget = null)
    {
        var song = new SongMetadata
        {
            Id = id,
            OwnerUserId = Owner,
            SourcePath = sourceRel is null ? $"{SourceDir}/song{id}.mp3" : $"{SourceDir}/{sourceRel}",
            FileSizeBytes = 1000,
            FileName = $"song{id}",
            Extension = ".flac",
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = artist,
            Title = title,
            DurationSeconds = duration,
            MusicBrainzId = mbid,
            LikedAtUtc = liked ? DateTime.UtcNow : null,
            LikeLastSyncedValue = mergeBase,
            LikeLastSyncedTarget = mergeTarget ?? (mergeBase is not null ? DefaultTarget : null),
            DestinationPath = destRel is null ? null : $"{DestDir}/{destRel}",
            LibraryBuildStatus = destRel is null ? LibraryBuildStatus.Pending : LibraryBuildStatus.Done,
        };
        return song;
    }

    private static NavidromeSong Nav(string id, string path, string? mbid = null, string? artist = null, string? title = null, int? dur = null)
        => new(id, title, artist, null, path, mbid, dur, null);

    private static MusicHoarderDbContext CreateDb()
        => new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private sealed class FakeClient : INavidromeClient
    {
        private readonly object _gate = new();
        private int _inFlightSearches;
        private int _maxConcurrentSearches;
        private int _searchCalls;

        public List<NavidromeSong> All { get; init; } = [];
        public HashSet<string> Starred { get; init; } = [];
        public HashSet<string> FailingIds { get; init; } = [];
        public List<(string Id, bool Star)> Ops { get; } = [];
        public int SearchDelayMs { get; init; }
        public int StarredCalls { get; private set; }
        public int SearchCalls => Volatile.Read(ref _searchCalls);
        public int MaxConcurrentSearches => Volatile.Read(ref _maxConcurrentSearches);
        public int StarBatchCalls { get; private set; }
        public int UnstarBatchCalls { get; private set; }
        public int SingleStarCalls { get; private set; }
        public int SingleUnstarCalls { get; private set; }

        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<IReadOnlyList<NavidromeSong>> GetStarredSongsAsync(CancellationToken ct)
        {
            StarredCalls++;
            return Task.FromResult<IReadOnlyList<NavidromeSong>>(All.Where(s => Starred.Contains(s.Id)).ToList());
        }

        public async Task<IReadOnlyList<NavidromeSong>> SearchSongsAsync(string query, int limit, CancellationToken ct)
        {
            Interlocked.Increment(ref _searchCalls);
            var current = Interlocked.Increment(ref _inFlightSearches);
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxConcurrentSearches);
                if (current <= observed) break;
            } while (Interlocked.CompareExchange(ref _maxConcurrentSearches, current, observed) != observed);

            try
            {
                if (SearchDelayMs > 0)
                    await Task.Delay(SearchDelayMs, ct);
                return All; // Find() filters by identity
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightSearches);
            }
        }

        public Task StarAsync(string songId, CancellationToken ct)
        {
            lock (_gate)
            {
                SingleStarCalls++;
                if (FailingIds.Contains(songId))
                    throw new NavidromeApiException(70, $"Not found: {songId}");
                Ops.Add((songId, true));
                Starred.Add(songId);
            }
            return Task.CompletedTask;
        }

        public Task UnstarAsync(string songId, CancellationToken ct)
        {
            lock (_gate)
            {
                SingleUnstarCalls++;
                if (FailingIds.Contains(songId))
                    throw new NavidromeApiException(70, $"Not found: {songId}");
                Ops.Add((songId, false));
                Starred.Remove(songId);
            }
            return Task.CompletedTask;
        }

        public Task StarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct)
        {
            lock (_gate)
            {
                StarBatchCalls++;
                if (songIds.Any(FailingIds.Contains))
                    throw new NavidromeApiException(70, "Batch contained invalid ID");
                foreach (var id in songIds)
                {
                    Ops.Add((id, true));
                    Starred.Add(id);
                }
            }
            return Task.CompletedTask;
        }

        public Task UnstarBatchAsync(IReadOnlyList<string> songIds, CancellationToken ct)
        {
            lock (_gate)
            {
                UnstarBatchCalls++;
                if (songIds.Any(FailingIds.Contains))
                    throw new NavidromeApiException(70, "Batch contained invalid ID");
                foreach (var id in songIds)
                {
                    Ops.Add((id, false));
                    Starred.Remove(id);
                }
            }
            return Task.CompletedTask;
        }
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
