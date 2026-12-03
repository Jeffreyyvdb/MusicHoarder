using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// The Inbox's name suggestions are read from stored rows. These pin what the rows hold (exactly the
/// reports), when they are detected again (on the first read, when an input moved, when the loop is
/// woken), what a decision removes at once, and that nothing is detected just because someone asked.
/// </summary>
public class InboxNameSuggestionRefresherTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task The_stored_rows_read_back_as_exactly_the_reports()
    {
        using var services = Services(InMemory());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();

        var stored = new InboxNameReports(
            await refresher.ReadArtistsAsync(Owner),
            await refresher.ReadAlbumPairsAsync(Owner),
            await refresher.ReadSplitAlbumsAsync(Owner));

        var detected = await DetectNow(services);
        Assert.Equal((2, 1, 2), (detected.Artists.Clusters.Count, detected.AlbumPairs.Count, detected.SplitAlbums.Count));
        Assert.Equal(Json(detected), Json(stored));
        Assert.Equal(new InboxNameCounts(2, 3), await refresher.CountAsync(Owner));
    }

    [Fact]
    public async Task The_first_read_detects_and_later_reads_answer_from_the_rows()
    {
        using var services = Services(InMemory());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();

        var first = await refresher.CountAsync(Owner);
        Assert.Equal(2, first.Artists);

        await RenameArtist(services, "Kanye Wst", "Kanye West");
        Assert.Equal(first, await refresher.CountAsync(Owner));

        Assert.True(await refresher.RefreshAsync(Owner));
        Assert.Equal(1, (await refresher.CountAsync(Owner)).Artists);
    }

    [Fact]
    public async Task A_new_process_answers_from_the_stored_rows()
    {
        var database = InMemory();
        using (var before = Services(database))
        {
            await Seed(before);
            await before.GetRequiredService<InboxNameSuggestionRefresher>().CountAsync(Owner);
        }

        var detector = new ScriptedDetector();
        using var restarted = Services(database, detector);
        Assert.Equal(new InboxNameCounts(2, 3), await restarted.GetRequiredService<InboxNameSuggestionRefresher>().CountAsync(Owner));
        Assert.Equal(0, detector.Detections);
    }

    [Fact]
    public async Task A_decision_removes_the_suggestions_it_settles_at_once_and_nothing_else()
    {
        using var services = Services(InMemory());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        await refresher.CountAsync(Owner);

        await refresher.SettleAsync(Owner, new InboxNameDecision.ArtistNames(["Somebody Else"]));
        await refresher.SettleAsync(Owner, new InboxNameDecision.AlbumTitles("JAY-Z", "Blueprint 4", "The Blueprint 3"));
        Assert.Equal(new InboxNameCounts(2, 3), await refresher.CountAsync(Owner));

        await refresher.SettleAsync(Owner, new InboxNameDecision.ArtistNames(["Kanye West", "Kanye Wst"]));
        Assert.Equal(new InboxNameCounts(1, 3), await refresher.CountAsync(Owner));
        Assert.DoesNotContain(
            (await refresher.ReadArtistsAsync(Owner)).Clusters.SelectMany(c => c.Variants),
            v => v.Name.StartsWith("Kanye", StringComparison.Ordinal));

        // The page sends the titles in either order and as it displays them.
        await refresher.SettleAsync(Owner, new InboxNameDecision.AlbumTitles("Jay-Z", "the blueprint 3", "BLUEPRINT 3"));
        Assert.Empty(await refresher.ReadAlbumPairsAsync(Owner));

        await refresher.SettleAsync(Owner, new InboxNameDecision.SplitAlbumsHealed());
        Assert.Equal(new InboxNameCounts(1, 0), await refresher.CountAsync(Owner));
    }

    [Fact]
    public async Task A_combined_credit_split_removes_that_credit()
    {
        using var services = Services(InMemory());
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            SeedUsers(db);
            db.Songs.AddRange(
                InboxNameDetectorTests.Song("/c/1.mp3", "One", album: "Single", artist: "Hef & Jayh"),
                InboxNameDetectorTests.Song("/c/2.mp3", "Two", album: "Other", artist: "Hef"),
                InboxNameDetectorTests.Song("/c/3.mp3", "Three", album: "Third", artist: "Jayh"));
            await db.SaveChangesAsync();
        }
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        var credit = Assert.Single((await refresher.ReadArtistsAsync(Owner)).CombinedCredits);

        await refresher.SettleAsync(Owner, new InboxNameDecision.CreditSplit(credit.Credit));

        Assert.Empty((await refresher.ReadArtistsAsync(Owner)).CombinedCredits);
    }

    [Fact]
    public async Task The_demo_accounts_rows_never_hold_the_instance_wide_split_albums()
    {
        using var services = Services(InMemory());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();

        Assert.Equal(2, (await refresher.ReadSplitAlbumsAsync(Owner)).Count);
        Assert.Empty(await refresher.ReadSplitAlbumsAsync(WellKnownUsers.DemoId));
        Assert.Equal(new InboxNameCounts(0, 0), await refresher.CountAsync(WellKnownUsers.DemoId));
    }

    [Fact]
    public async Task The_background_job_detects_again_for_every_stored_owner_when_a_decision_wakes_it()
    {
        using var services = Services(InMemory());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        await refresher.CountAsync(Owner);
        await RenameArtist(services, "Kanye Wst", "Kanye West");

        await ((IHostedService)refresher).StartAsync(CancellationToken.None);
        try
        {
            refresher.Wake();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (await StoredArtists(services) != 1 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.Equal(1, await StoredArtists(services));
        }
        finally
        {
            await ((IHostedService)refresher).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_pass_that_fails_is_tried_again_once_the_gap_has_passed()
    {
        var detector = new ScriptedDetector { Activity = "a", Stamp = [1], Clusters = 2 };
        using var services = Services(InMemory(), detector);
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            SeedUsers(db);
            await db.SaveChangesAsync();
        }
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        await refresher.CountAsync(Owner);

        await ((IHostedService)refresher).StartAsync(CancellationToken.None);
        try
        {
            // The loop's first pass has taken its stamp once it has read it once more than the first read did;
            // what it does after that uses only what it read.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (detector.StampReads < 2 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.True(detector.StampReads >= 2);

            // Activity last: a pass that sees it moved must also see the new stamp.
            detector.Stamp = [2];
            detector.Clusters = 1;
            detector.FailNextStamp = true;
            detector.Activity = "b";

            deadline = DateTime.UtcNow.AddSeconds(10);
            while (await StoredArtists(services) != 1 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.Equal(1, await StoredArtists(services));
            Assert.False(detector.FailNextStamp);
        }
        finally
        {
            await ((IHostedService)refresher).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_gate_that_cannot_be_read_lets_detection_through()
    {
        var detector = new ScriptedDetector { Activity = "a", Stamp = [1], Clusters = 2, ActivityFails = true };
        using var services = Services(InMemory(), detector);
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            SeedUsers(db);
            await db.SaveChangesAsync();
        }
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        await refresher.CountAsync(Owner);
        (detector.Stamp, detector.Clusters) = ([2], 1);

        await ((IHostedService)refresher).StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (await StoredArtists(services) != 1 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.Equal(1, await StoredArtists(services));
        }
        finally
        {
            await ((IHostedService)refresher).StopAsync(CancellationToken.None);
        }
    }

    // The rows outlive a deploy, so a build whose detectors find differently must detect again.
    [PostgresFact]
    public async Task Another_build_of_the_detectors_moves_the_stamp()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        using var scope = services.CreateScope();
        var p = scope.ServiceProvider;
        InboxNameDetector Build(string build) => new(
            p.GetRequiredService<MusicHoarderDbContext>(),
            p.GetRequiredService<IArtistDuplicateService>(),
            p.GetRequiredService<IAlbumDuplicateDetector>(),
            p.GetRequiredService<IAlbumSplitHealer>(),
            p.GetRequiredService<Microsoft.Extensions.Options.IOptions<MusicEnricherOptions>>(),
            build);

        var stamp = await Build("one").StampAsync(Owner);
        Assert.Equal(stamp, await Build("one").StampAsync(Owner));
        Assert.NotEqual(stamp, await Build("two").StampAsync(Owner));
    }

    [PostgresFact]
    public async Task A_refresh_detects_when_and_only_when_an_input_moved()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();

        Assert.True(await refresher.RefreshAsync(Owner));
        Assert.False(await refresher.RefreshAsync(Owner));

        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var played = await db.Songs.FirstAsync(s => s.Album == "The Blueprint 3");
            played.PlayCount += 1;
            played.LibraryBuildStatus = LibraryBuildStatus.Pending;
            await db.SaveChangesAsync();
        }
        Assert.False(await refresher.RefreshAsync(Owner));

        await RenameArtist(services, "Kanye Wst", "Kanye West");
        Assert.True(await refresher.RefreshAsync(Owner));
        Assert.Equal(1, (await refresher.CountAsync(Owner)).Artists);

        using (var scope = services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IArtistDuplicateService>()
                .DismissAsync(Owner, ["Lauryn Hill", "Ms. Lauryn Hill"]);
        Assert.True(await refresher.RefreshAsync(Owner));
        Assert.Equal(0, (await refresher.CountAsync(Owner)).Artists);
    }

    // Another library's songs are in none of the library owner's reports, so writing them is no
    // reason to detect again.
    [PostgresFact]
    public async Task Another_librarys_writes_do_not_move_the_library_owners_stamp()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        Assert.True(await refresher.RefreshAsync(Owner));

        await AddSong(InboxNameDetectorTests.Song("/m/1.mp3", "One", album: "Discovery", artist: "Daft Punk", owner: TestUsers.FriendId));
        Assert.False(await refresher.RefreshAsync(Owner));

        await AddSong(InboxNameDetectorTests.Song("/o/1.mp3", "One", album: "Discovery", artist: "Daft Punk"));
        Assert.True(await refresher.RefreshAsync(Owner));

        async Task AddSong(SongMetadata song)
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.Songs.Add(song);
            await db.SaveChangesAsync();
        }
    }

    // A decision removes rows by what the page sent. When it changed nothing the stamp covers
    // (a dismissal of two spellings with one key answers 0 pairs), the next detection must put
    // the rows back rather than trust an unchanged stamp.
    [PostgresFact]
    public async Task A_settled_row_the_library_still_has_comes_back_at_the_next_detection()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        Assert.Equal(new InboxNameCounts(2, 3), await refresher.CountAsync(Owner));

        await refresher.SettleAsync(Owner, new InboxNameDecision.ArtistNames(["Kanye Wst"]));
        await refresher.SettleAsync(Owner, new InboxNameDecision.SplitAlbumsHealed());
        Assert.Equal(new InboxNameCounts(1, 1), await refresher.CountAsync(Owner));

        Assert.True(await refresher.RefreshAsync(Owner));
        Assert.Equal(new InboxNameCounts(2, 3), await refresher.CountAsync(Owner));
    }

    // During a deploy the old and the new API both run, each with its own write lock.
    [PostgresFact]
    public async Task Two_processes_detecting_at_once_never_store_a_suggestion_twice()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var first = Services(() => database.NewContext());
        using var second = Services(() => database.NewContext());
        await Seed(first);
        await first.GetRequiredService<InboxNameSuggestionRefresher>().CountAsync(Owner);
        await RenameArtist(first, "Lauryn Hill", "Lauryn Hil");

        for (var round = 0; round < 5; round++)
        {
            using (var scope = first.CreateScope())
            {
                foreach (var set in scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameSuggestionSets)
                    set.InputStamp = null;
                await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().SaveChangesAsync();
            }
            await Task.WhenAll(
                Attempt(first.GetRequiredService<InboxNameSuggestionRefresher>().RefreshAsync(Owner)),
                Attempt(second.GetRequiredService<InboxNameSuggestionRefresher>().RefreshAsync(Owner)));

            Assert.Equal(Json(await DetectNow(first)), Json(new InboxNameReports(
                await first.GetRequiredService<InboxNameSuggestionRefresher>().ReadArtistsAsync(Owner),
                await first.GetRequiredService<InboxNameSuggestionRefresher>().ReadAlbumPairsAsync(Owner),
                await first.GetRequiredService<InboxNameSuggestionRefresher>().ReadSplitAlbumsAsync(Owner))));
        }

        // The loser of a race fails its save; the loop tries again later.
        static async Task Attempt(Task<bool> refresh)
        {
            try { await refresh; }
            catch (DbUpdateException) { }
        }
    }

    [PostgresFact]
    public async Task A_changed_setting_moves_the_stamp()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        using var scope = services.CreateScope();
        var p = scope.ServiceProvider;
        InboxNameDetector With(string destination)
        {
            var options = Microsoft.Extensions.Options.Options.Create(
                new MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = destination });
            return new InboxNameDetector(
                p.GetRequiredService<MusicHoarderDbContext>(),
                p.GetRequiredService<IArtistDuplicateService>(),
                p.GetRequiredService<IAlbumDuplicateDetector>(),
                p.GetRequiredService<IAlbumSplitHealer>(),
                options);
        }

        Assert.Equal(await With("/old").StampAsync(Owner), await With("/old").StampAsync(Owner));
        Assert.NotEqual(await With("/old").StampAsync(Owner), await With("/new").StampAsync(Owner));
    }

    [PostgresFact]
    public async Task The_background_job_follows_a_rename_with_no_decision_and_leaves_a_play_alone()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameSuggestionRefresher>();
        await refresher.CountAsync(Owner);

        await ((IHostedService)refresher).StartAsync(CancellationToken.None);
        try
        {
            var detected = await DetectedAt(services);
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                (await db.Songs.FirstAsync(s => s.Album == "The Blueprint 3")).PlayCount += 1;
                await db.SaveChangesAsync();
            }
            await RenameArtist(services, "Kanye Wst", "Kanye West");

            // Postgres publishes an idle writer's counters about 10 s after its commit.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await StoredArtists(services) != 1 && DateTime.UtcNow < deadline)
                await Task.Delay(200);
            Assert.Equal(1, await StoredArtists(services));
            Assert.NotEqual(detected, await DetectedAt(services));
        }
        finally
        {
            await ((IHostedService)refresher).StopAsync(CancellationToken.None);
        }
    }

    [PostgresFact]
    public async Task The_activity_read_moves_after_a_write()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);

        async Task<string?> Activity()
        {
            using var scope = services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IInboxNameDetector>().ActivityAsync();
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        var settled = await Activity();
        Assert.NotNull(settled);
        await RenameArtist(services, "JAY-Z", "Jay-Z");
        var moved = settled;
        while (moved == settled && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            moved = await Activity();
        }
        Assert.NotEqual(settled, moved);
    }

    [Fact]
    public void The_activity_read_watches_every_table_the_stamp_reads()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var stamped = Regex.Matches(InboxNameDetector.BuildVersionSql(db), @"FROM (""[^""]+"")")
            .Select(m => m.Groups[1].Value)
            .ToList();
        var activity = InboxNameDetector.BuildActivitySql(db);

        Assert.Equal(InboxNameDetector.StampedTables.Length, stamped.Count);
        Assert.All(stamped, table => Assert.Contains($"'{table}'::regclass", activity));
    }

    private static Func<MusicHoarderDbContext> InMemory()
    {
        var name = Guid.NewGuid().ToString("N");
        return () => new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(name).Options);
    }

    private static ServiceProvider Services(Func<MusicHoarderDbContext> database, IInboxNameDetector? detector = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => database());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new MusicEnricherOptions
            {
                SourceDirectory = "/source", DestinationDirectory = "/dest",
                InboxNameSuggestionPollSeconds = 1, InboxNameSuggestionMinRecheckSeconds = 1,
            }));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<BackgroundWorkStatus>();
        services.AddScoped<IArtistDuplicateService, ArtistDuplicateService>();
        services.AddScoped<IAlbumDuplicateDetector, AlbumDuplicateDetector>();
        services.AddScoped<IAlbumIdentityReconciler, AlbumIdentityReconciler>();
        services.AddScoped<IDestinationPathResolver, DestinationPathResolver>();
        services.AddScoped<IAlbumSplitHealer, AlbumSplitHealer>();
        if (detector is null)
            services.AddScoped<IInboxNameDetector, InboxNameDetector>();
        else
            services.AddSingleton(detector);
        services.AddSingleton<InboxNameSuggestionRefresher>();
        return services.BuildServiceProvider();
    }

    private static async Task Seed(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        SeedUsers(db);
        InboxNameDetectorTests.SeedLibrary(db);
        await db.SaveChangesAsync();
    }

    /// <summary>The owner is an admin and the demo account is the demo; a migrated database has both rows.</summary>
    private static void SeedUsers(MusicHoarderDbContext db)
    {
        if (!db.Users.IgnoreQueryFilters().Any(u => u.Id == Owner))
            db.Users.Add(new User { Id = Owner, Email = "owner@example.com", EmailNormalized = "OWNER@EXAMPLE.COM", Role = UserRole.Admin });
        if (!db.Users.IgnoreQueryFilters().Any(u => u.Id == WellKnownUsers.DemoId))
            db.Users.Add(new User { Id = WellKnownUsers.DemoId, Email = "demo@example.com", EmailNormalized = "DEMO@EXAMPLE.COM", Role = UserRole.Demo });
    }

    private static async Task RenameArtist(IServiceProvider services, string from, string to)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        foreach (var song in await db.Songs.Where(s => s.Artist == from).ToListAsync())
            song.Artist = song.AlbumArtist = to;
        await db.SaveChangesAsync();
    }

    private static async Task<InboxNameReports> DetectNow(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IInboxNameDetector>().DetectAsync(Owner, splitAlbums: true);
    }

    // The reports hold lists, which records compare by reference.
    private static string Json(InboxNameReports reports) => JsonSerializer.Serialize(reports);

    private static async Task<int> StoredArtists(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameSuggestions
            .CountAsync(r => r.OwnerUserId == Owner
                && (r.Kind == InboxNameSuggestionKind.ArtistSpelling || r.Kind == InboxNameSuggestionKind.CombinedCredit));
    }

    private static async Task<DateTime?> DetectedAt(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameSuggestionSets
            .AsNoTracking().FirstOrDefaultAsync(s => s.OwnerUserId == Owner))?.ComputedAtUtc;
    }

    /// <summary>Inputs a test sets by hand; the stamp read can be made to fail once.</summary>
    private sealed class ScriptedDetector : IInboxNameDetector
    {
        public volatile string? Activity;
        public volatile byte[]? Stamp;
        public volatile int Clusters;
        public volatile bool FailNextStamp;
        public volatile bool ActivityFails;
        private int _stampReads;
        public int StampReads => Volatile.Read(ref _stampReads);
        public int Detections { get; private set; }

        public Task<InboxNameReports> DetectAsync(Guid ownerUserId, bool splitAlbums, CancellationToken ct = default)
        {
            Detections++;
            var clusters = Enumerable.Range(0, Clusters)
                .Select(i => new ArtistDuplicateCluster($"Artist {i}", [new ArtistNameStat($"Artist {i}", 1, [])], []))
                .ToList();
            return Task.FromResult(new InboxNameReports(new ArtistDuplicateReport(clusters, []), [], []));
        }

        /// <summary>Counts a read once it has taken its inputs, so a test that waits on the count changes none mid-read.</summary>
        public Task<byte[]?> StampAsync(Guid ownerUserId, CancellationToken ct = default)
        {
            try
            {
                if (FailNextStamp)
                {
                    FailNextStamp = false;
                    throw new TimeoutException("stamp read timed out");
                }
                return Task.FromResult(Stamp);
            }
            finally
            {
                Interlocked.Increment(ref _stampReads);
            }
        }

        public Task<string?> ActivityAsync(CancellationToken ct = default) =>
            ActivityFails ? throw new InvalidOperationException("permission denied for pg_stat_user_tables") : Task.FromResult(Activity);
    }
}
