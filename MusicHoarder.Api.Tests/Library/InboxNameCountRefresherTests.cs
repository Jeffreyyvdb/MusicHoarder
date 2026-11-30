using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// The Inbox's name counts are read from a stored row. These pin when that row is recounted: on the
/// first read, after a decision, when an input moved (Postgres), and never just because someone asked.
/// </summary>
public class InboxNameCountRefresherTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task The_first_read_counts_and_stores_and_later_reads_answer_from_the_row()
    {
        using var services = Services(InMemory());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameCountRefresher>();

        var first = await refresher.GetAsync(Owner);
        Assert.Equal(await CountNow(services), first);
        Assert.Equal(2, first.Artists);

        await RenameArtist(services, "Kanye Wst", "Kanye West");
        Assert.Equal(first, await refresher.GetAsync(Owner));

        refresher.MarkStale();
        Assert.Equal(1, (await refresher.GetAsync(Owner)).Artists);
        Assert.Equal(await CountNow(services), await refresher.GetAsync(Owner));
    }

    [Fact]
    public async Task A_new_process_answers_from_the_stored_row()
    {
        var database = InMemory();
        using (var before = Services(database))
        {
            await Seed(before);
            await before.GetRequiredService<InboxNameCountRefresher>().GetAsync(Owner);
        }

        var counter = new CountingCounter();
        using var restarted = Services(database, counter);
        Assert.Equal(2, (await restarted.GetRequiredService<InboxNameCountRefresher>().GetAsync(Owner)).Artists);
        Assert.Equal(0, counter.Counts);
    }

    [Fact]
    public async Task The_background_job_recounts_every_stored_owner_when_a_decision_wakes_it()
    {
        using var services = Services(InMemory());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameCountRefresher>();
        await refresher.GetAsync(Owner);
        await RenameArtist(services, "Kanye Wst", "Kanye West");

        await ((IHostedService)refresher).StartAsync(CancellationToken.None);
        try
        {
            refresher.MarkStale();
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
        var counter = new ScriptedCounter { Activity = "a", Stamp = [1], Counts = new InboxNameCounts(2, 0) };
        var database = InMemory();
        using var services = Services(database, counter);
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            SeedOwner(db);
            await db.SaveChangesAsync();
        }
        var refresher = services.GetRequiredService<InboxNameCountRefresher>();
        await refresher.GetAsync(Owner);

        await ((IHostedService)refresher).StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(1500);
            counter.Activity = "b";
            counter.Stamp = [2];
            counter.Counts = new InboxNameCounts(1, 0);
            counter.FailNextStamp = true;

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (await StoredArtists(services) != 1 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.Equal(1, await StoredArtists(services));
            Assert.False(counter.FailNextStamp);
        }
        finally
        {
            await ((IHostedService)refresher).StopAsync(CancellationToken.None);
        }
    }

    [PostgresFact]
    public async Task A_refresh_recounts_when_and_only_when_an_input_moved()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameCountRefresher>();

        Assert.True((await refresher.RefreshAsync(Owner)).Recounted);
        Assert.False((await refresher.RefreshAsync(Owner)).Recounted);

        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var played = await db.Songs.FirstAsync(s => s.Album == "The Blueprint 3");
            played.PlayCount += 1;
            played.LibraryBuildStatus = LibraryBuildStatus.Pending;
            await db.SaveChangesAsync();
        }
        Assert.False((await refresher.RefreshAsync(Owner)).Recounted);

        await RenameArtist(services, "Kanye Wst", "Kanye West");
        Assert.Equal((new InboxNameCounts(1, (await CountNow(services)).Albums), true), await refresher.RefreshAsync(Owner));

        using (var scope = services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IArtistDuplicateService>()
                .DismissAsync(Owner, ["Lauryn Hill", "Ms. Lauryn Hill"]);
        Assert.Equal(0, (await refresher.RefreshAsync(Owner)).Counts.Artists);
    }

    [PostgresFact]
    public async Task The_background_job_follows_a_rename_with_no_decision_and_leaves_a_play_alone()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        using var services = Services(() => database.NewContext());
        await Seed(services);
        var refresher = services.GetRequiredService<InboxNameCountRefresher>();
        await refresher.GetAsync(Owner);

        await ((IHostedService)refresher).StartAsync(CancellationToken.None);
        try
        {
            var counted = await StoredComputedAt(services);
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
            Assert.NotEqual(counted, await StoredComputedAt(services));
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
            return await scope.ServiceProvider.GetRequiredService<IInboxNameCounter>().ActivityAsync();
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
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

        var stamped = Regex.Matches(InboxNameCounter.BuildVersionSql(db), @"FROM (""[^""]+"")")
            .Select(m => m.Groups[1].Value)
            .ToList();
        var activity = InboxNameCounter.BuildActivitySql(db);

        Assert.Equal(InboxNameCounter.StampedTables.Length, stamped.Count);
        Assert.All(stamped, table => Assert.Contains($"'{table}'::regclass", activity));
    }

    private static Func<MusicHoarderDbContext> InMemory()
    {
        var name = Guid.NewGuid().ToString("N");
        return () => new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(name).Options);
    }

    private static ServiceProvider Services(Func<MusicHoarderDbContext> database, IInboxNameCounter? counter = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => database());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new MusicEnricherOptions
            {
                SourceDirectory = "/source", DestinationDirectory = "/dest",
                InboxNameCountPollSeconds = 1, InboxNameCountMinRecountSeconds = 1,
            }));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<BackgroundWorkStatus>();
        services.AddSingleton<DetectionCountMemo>();
        services.AddScoped<IArtistDuplicateService, ArtistDuplicateService>();
        services.AddScoped<IAlbumDuplicateDetector, AlbumDuplicateDetector>();
        services.AddScoped<IAlbumIdentityReconciler, AlbumIdentityReconciler>();
        services.AddScoped<IDestinationPathResolver, DestinationPathResolver>();
        services.AddScoped<IAlbumSplitHealer, AlbumSplitHealer>();
        if (counter is null)
            services.AddScoped<IInboxNameCounter, InboxNameCounter>();
        else
            services.AddSingleton(counter);
        services.AddSingleton<InboxNameCountRefresher>();
        return services.BuildServiceProvider();
    }

    private static async Task Seed(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        SeedOwner(db);
        InboxNameCounterTests.SeedLibrary(db);
        await db.SaveChangesAsync();
    }

    /// <summary>The owner is an admin; a migrated database already has the row.</summary>
    private static void SeedOwner(MusicHoarderDbContext db)
    {
        if (!db.Users.IgnoreQueryFilters().Any(u => u.Id == Owner))
            db.Users.Add(new User { Id = Owner, Email = "owner@example.com", EmailNormalized = "OWNER@EXAMPLE.COM", Role = UserRole.Admin });
    }

    private static async Task RenameArtist(IServiceProvider services, string from, string to)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        foreach (var song in await db.Songs.Where(s => s.Artist == from).ToListAsync())
            song.Artist = song.AlbumArtist = to;
        await db.SaveChangesAsync();
    }

    private static async Task<InboxNameCounts> CountNow(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IInboxNameCounter>().CountAsync(Owner);
    }

    private static async Task<int?> StoredArtists(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameCounts
            .AsNoTracking().FirstOrDefaultAsync(r => r.OwnerUserId == Owner))?.Artists;
    }

    private static async Task<DateTime?> StoredComputedAt(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameCounts
            .AsNoTracking().FirstOrDefaultAsync(r => r.OwnerUserId == Owner))?.ComputedAtUtc;
    }

    /// <summary>Inputs a test sets by hand; the stamp read can be made to fail once.</summary>
    private sealed class ScriptedCounter : IInboxNameCounter
    {
        public volatile string? Activity;
        public volatile byte[]? Stamp;
        public volatile InboxNameCounts Counts = new(0, 0);
        public volatile bool FailNextStamp;

        public Task<InboxNameCounts> CountAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Counts);

        public Task<byte[]?> StampAsync(Guid ownerUserId, CancellationToken ct = default)
        {
            if (FailNextStamp)
            {
                FailNextStamp = false;
                throw new TimeoutException("stamp read timed out");
            }
            return Task.FromResult(Stamp);
        }

        public Task<string?> ActivityAsync(CancellationToken ct = default) => Task.FromResult(Activity);
    }

    private sealed class CountingCounter : IInboxNameCounter
    {
        public int Counts { get; private set; }

        public Task<InboxNameCounts> CountAsync(Guid ownerUserId, CancellationToken ct = default)
        {
            Counts++;
            return Task.FromResult(new InboxNameCounts(0, 0));
        }

        public Task<byte[]?> StampAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

        public Task<string?> ActivityAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
    }
}
