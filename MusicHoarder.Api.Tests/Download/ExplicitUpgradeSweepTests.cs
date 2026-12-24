using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.CleanEdits;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Download;

public sealed class ExplicitUpgradeSweepTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    private readonly DbContextOptions<MusicHoarderDbContext> _options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options;
    private readonly string _folder = Directory.CreateTempSubdirectory("explicit-sweep").FullName;
    private readonly ScriptedReferences _references = new();
    private readonly QualityUpgradeChannel _channel = new();
    private CleanEditSweep? _checks;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private MusicHoarderDbContext NewContext() => new(_options);

    private async Task<int> SweepAsync(
        bool automatic = true,
        bool provider = true,
        bool lossyOnly = false,
        Func<MusicHoarderDbContext>? contexts = null,
        IRuntimeSettingsService? runtimeSettings = null)
    {
        contexts ??= NewContext;
        var services = new ServiceCollection();
        services.AddScoped(_ => contexts());
        _checks ??= new CleanEditSweep(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new CleanEditChecker(new SilentDecoder(), _references, NullLogger<CleanEditChecker>.Instance),
            new Lifetime(CancellationToken.None),
            NullLogger<CleanEditSweep>.Instance);
        await using var db = contexts();
        var queued = await new ExplicitUpgradeSweep(
            db, provider ? [new AnyProvider(lossyOnly)] : [], [], _channel, _checks, new OwnerLookupService(),
            CleanEditSettings.Enricher(automatic: automatic), CleanEditSettings.Slskd(), TimeProvider.System,
            NullLogger<ExplicitUpgradeSweep>.Instance, runtimeSettings: runtimeSettings).SweepAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_checks.ProgressFor(Owner).Running)
        {
            Assert.True(DateTime.UtcNow < deadline, "the check did not finish");
            await Task.Delay(10);
        }
        return queued;
    }

    /// <summary>A built download; with a verdict, its check is for the file as it is.</summary>
    private async Task<int> AddSongAsync(
        MusicHoarderDbContext db, string title, CleanEditVerdict? verdict, string sourceFolder = "/downloads")
    {
        var path = Path.Combine(_folder, title + ".flac");
        await File.WriteAllBytesAsync(path, new byte[4]);
        var song = new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = $"{sourceFolder}/{title}.flac",
            FileName = title + ".flac",
            Extension = ".flac",
            FileSizeBytes = 4,
            Fingerprint = "fp",
            Artist = "Artist",
            Title = title,
            DestinationPath = path,
            LibraryBuildStatus = LibraryBuildStatus.Done,
            LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        if (verdict is { } found)
        {
            db.CleanEditChecks.Add(new CleanEditCheck
            {
                SongId = song.Id,
                OwnerUserId = Owner,
                Verdict = found,
                FileStamp = CleanEditSweep.FileStamp(path)!,
                CheckedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        return song.Id;
    }

    private static async Task AddRequestAsync(
        MusicHoarderDbContext db, int songId, UpgradeRequestStatus status, TimeSpan age, UpgradeGoal goal = UpgradeGoal.ExplicitEdition)
    {
        db.UpgradeRequests.Add(new UpgradeRequest
        {
            SongId = songId,
            OwnerUserId = Owner,
            Status = status,
            Goal = goal,
            Error = "reason",
            CreatedAtUtc = DateTime.UtcNow - age,
            UpdatedAtUtc = DateTime.UtcNow - age,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Clean_and_muted_downloads_are_queued_for_their_explicit_version_and_nothing_else_is()
    {
        await using var db = NewContext();
        var clean = await AddSongAsync(db, "clean", CleanEditVerdict.CleanMaster);
        var muted = await AddSongAsync(db, "muted", CleanEditVerdict.MutedWords);
        await AddSongAsync(db, "explicit", CleanEditVerdict.Explicit);
        await AddSongAsync(db, "unsettled", CleanEditVerdict.Inconclusive);
        await AddSongAsync(db, "own file", CleanEditVerdict.CleanMaster, sourceFolder: "/src");
        await AddSongAsync(db, "replaced since", CleanEditVerdict.CleanMaster);
        await File.WriteAllBytesAsync(Path.Combine(_folder, "replaced since.flac"), new byte[9]);

        Assert.Equal(2, await SweepAsync());

        var requests = await db.UpgradeRequests.AsNoTracking().OrderBy(r => r.SongId).ToListAsync();
        Assert.Equal([clean, muted], requests.Select(r => r.SongId));
        Assert.All(requests, r => Assert.Equal((UpgradeGoal.ExplicitEdition, UpgradeTrigger.Auto), (r.Goal, r.Trigger)));
        Assert.True(_channel.Reader.TryRead(out var first));
        Assert.Equal(requests[0].Id, first);
        Assert.Equal(0, await SweepAsync()); // each is under way now
    }

    [Fact]
    public async Task Songs_without_a_check_are_checked_without_anyone_asking()
    {
        await using var db = NewContext();
        var song = await AddSongAsync(db, "new download", verdict: null);

        await SweepAsync();

        Assert.Equal(song, (await db.CleanEditChecks.AsNoTracking().SingleAsync()).SongId);

        // Within the interval the library is not walked again.
        await AddSongAsync(db, "later download", verdict: null);
        await SweepAsync();
        Assert.Equal(1, _references.Lookups);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Switched_off_or_with_no_provider_it_neither_checks_nor_queues(bool automatic, bool provider)
    {
        await using var db = NewContext();
        await AddSongAsync(db, "clean", CleanEditVerdict.CleanMaster);
        await AddSongAsync(db, "unchecked", verdict: null);

        Assert.Equal(0, await SweepAsync(automatic, provider));

        Assert.Equal(0, _references.Lookups);
    }

    [Fact]
    public async Task A_lossless_song_waits_while_every_provider_is_lossy()
    {
        await using var db = NewContext();
        await AddSongAsync(db, "lossless", CleanEditVerdict.CleanMaster);
        var lossy = await AddSongAsync(db, "lossy", CleanEditVerdict.CleanMaster);
        (await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == lossy)).Extension = ".opus";
        await db.SaveChangesAsync();

        Assert.Equal(1, await SweepAsync(lossyOnly: true));

        Assert.Equal(lossy, (await db.UpgradeRequests.AsNoTracking().SingleAsync()).SongId);
    }

    public static TheoryData<UpgradeRequestStatus, double, UpgradeGoal, bool> Earlier => new()
    {
        { UpgradeRequestStatus.NotFound, 1, UpgradeGoal.ExplicitEdition, false },
        { UpgradeRequestStatus.NotFound, 31, UpgradeGoal.ExplicitEdition, true },
        { UpgradeRequestStatus.Deferred, 0.5, UpgradeGoal.ExplicitEdition, false },
        { UpgradeRequestStatus.Deferred, 2, UpgradeGoal.ExplicitEdition, true },
        // A search for better quality says nothing about the explicit version, unless it is still running.
        { UpgradeRequestStatus.NotFound, 1, UpgradeGoal.BetterQuality, true },
        { UpgradeRequestStatus.Searching, 1, UpgradeGoal.BetterQuality, false },
    };

    [Theory]
    [MemberData(nameof(Earlier))]
    public async Task An_earlier_search_holds_a_song_back_for_as_long_as_it_should(
        UpgradeRequestStatus status, double daysAgo, UpgradeGoal goal, bool queued)
    {
        await using var db = NewContext();
        await AddRequestAsync(db, await AddSongAsync(db, "clean", CleanEditVerdict.CleanMaster), status, TimeSpan.FromDays(daysAgo), goal);

        Assert.Equal(queued ? 1 : 0, await SweepAsync());
    }

    [Fact]
    public async Task Kept_clean_edits_are_skipped_by_the_sweep_until_restored()
    {
        await using var db = NewContext();
        var kept = await AddSongAsync(db, "kept", CleanEditVerdict.CleanMaster);
        var active = await AddSongAsync(db, "active", CleanEditVerdict.CleanMaster);
        var check = await db.CleanEditChecks.IgnoreQueryFilters().SingleAsync(c => c.SongId == kept);
        check.KeptClean = true;
        check.KeptAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        Assert.Equal(1, await SweepAsync());
        Assert.Equal(active, (await db.UpgradeRequests.AsNoTracking().SingleAsync()).SongId);
    }

    [Fact]
    public async Task RuntimeSettings_override_can_disable_automatic_explicit_upgrades()
    {
        await using var db = NewContext();
        await AddSongAsync(db, "clean", CleanEditVerdict.CleanMaster);

        Assert.Equal(0, await SweepAsync(automatic: true, runtimeSettings: new FixedRuntimeSettings(false)));
        Assert.Empty(await db.UpgradeRequests.AsNoTracking().ToListAsync());
    }

    [PostgresFact]
    public async Task The_sweep_and_the_page_run_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var db = database.NewContext())
        {
            await AddSongAsync(db, "a due", CleanEditVerdict.CleanMaster);
            var tried = await AddSongAsync(db, "b tried", CleanEditVerdict.MutedWords);
            await AddRequestAsync(db, tried, UpgradeRequestStatus.Deferred, TimeSpan.FromHours(20));
            await AddRequestAsync(db, tried, UpgradeRequestStatus.NotFound, TimeSpan.FromHours(2));
            await AddSongAsync(db, "c own", CleanEditVerdict.CleanMaster, sourceFolder: "/src");
        }

        Assert.Equal(1, await SweepAsync(contexts: () => database.NewContext()));

        await using var caller = database.NewContextFor(TestCurrentUserAccessor.OwnerUser);
        var list = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<CleanEditEndpoints.CleanEditListDto>>(
            await CleanEditEndpoints.List(
                caller, CleanEditSettings.Enricher(), CleanEditSettings.Slskd(), null, null, CancellationToken.None,
                upgradeProviders: [new AnyProvider(lossyOnly: false)])).Value!;
        Assert.Equal(["searching", "notFound", "ownFile"], list.Items.Select(i => i.ExplicitVersion!.State));
        Assert.Equal("reason", list.Items[1].ExplicitVersion!.Detail);
    }

    private sealed class AnyProvider(bool lossyOnly) : IUpgradeProvider
    {
        public string Name => "fake";
        public bool CanUpgrade(UpgradeFloor floor) => !lossyOnly || floor.Tier < AudioCodecTier.Lossless;
        public Task<DownloadResult> DownloadBetterAsync(DownloadRequest req, UpgradeFloor floor, CancellationToken ct) =>
            Task.FromResult(DownloadResult.Missing("test"));
    }

    private sealed class FixedRuntimeSettings(bool automaticExplicitUpgrades) : IRuntimeSettingsService
    {
        private readonly EffectiveSettings _effective = new(
            true, true, true, true, true, true, false, false, false, false, null,
            AutomaticExplicitUpgradesEnabled: automaticExplicitUpgrades);

        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(_effective);
        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) => Task.FromResult(_effective);
    }
}
