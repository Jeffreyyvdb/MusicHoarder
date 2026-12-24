using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.CleanEdits;

public class CleanEditEndpointsTests
{
    private readonly DbContextOptions<MusicHoarderDbContext> _options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options;

    private async Task<int> AddAsync(
        string artist,
        string title,
        CleanEditVerdict? verdict,
        bool deleted = false,
        string? evidence = null,
        double? margin = null,
        string sourceFolder = "/src",
        string extension = ".flac",
        bool keptClean = false)
    {
        await using var db = new MusicHoarderDbContext(_options);
        var song = new SongMetadata
        {
            OwnerUserId = TestUsers.OwnerId,
            SourcePath = $"{sourceFolder}/{title}{extension}",
            FileName = title + extension,
            Extension = extension,
            FileSizeBytes = 1,
            Fingerprint = "fp",
            Artist = artist,
            Title = title,
            Album = "Album",
            DestinationPath = $"/dst/{title}{extension}",
            DeletedAtUtc = deleted ? DateTime.UtcNow : null,
            LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        if (verdict is not { } v)
            return song.Id;
        db.CleanEditChecks.Add(new CleanEditCheck
        {
            SongId = song.Id,
            OwnerUserId = TestUsers.OwnerId,
            Verdict = v,
            Margin = margin,
            EvidenceJson = evidence,
            FileStamp = "stamp",
            CheckedAtUtc = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            KeptClean = keptClean,
            KeptAtUtc = keptClean ? new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc) : null,
        });
        await db.SaveChangesAsync();
        return song.Id;
    }

    private async Task<CleanEditEndpoints.CleanEditListDto> ListAsync(
        int? limit = null,
        int? offset = null,
        bool? kept = null,
        IEnumerable<IUpgradeProvider>? providers = null,
        IRuntimeSettingsService? runtimeSettings = null)
    {
        await using var db = new MusicHoarderDbContext(_options);
        var result = await CleanEditEndpoints.List(
            db,
            CleanEditSettings.Enricher(),
            CleanEditSettings.Slskd(),
            limit,
            offset,
            CancellationToken.None,
            kept: kept,
            runtimeSettings: runtimeSettings,
            upgradeProviders: providers);
        return Assert.IsType<Ok<CleanEditEndpoints.CleanEditListDto>>(result).Value!;
    }

    [Fact]
    public async Task It_lists_the_clean_and_muted_songs_with_their_evidence_and_counts_every_verdict()
    {
        var evidence = new CleanEditEvidence(
            [new ReferenceUsed(Edition.Explicit, "deezer:1", 10, 0.97), new ReferenceUsed(Edition.Clean, "itunes:2", 10, 0.95)],
            "deezer:1~itunes:2",
            [53, 64.3]).ToJson();
        await AddAsync("Kid Cudi", "Make Her Say", CleanEditVerdict.MutedWords, evidence: evidence, margin: 0.52);
        await AddAsync("Kanye West", "Stronger", CleanEditVerdict.CleanMaster);
        await AddAsync("Kanye West", "Flashing Lights", CleanEditVerdict.Explicit);
        await AddAsync("Kanye West", "Runaway", CleanEditVerdict.Failed);
        await AddAsync("Kanye West", "Gold Digger", null);
        await AddAsync("Gone", "Deleted", CleanEditVerdict.CleanMaster, deleted: true);

        var list = await ListAsync();

        Assert.Equal<string?>(["Stronger", "Make Her Say"], list.Items.Select(i => i.Title));
        var muted = list.Items.Single(i => i.Verdict == "mutedWords");
        Assert.Equal(0.52, muted.Margin);
        Assert.Equal(new[] { 53.0, 64.3 }, muted.MutedAtSeconds);
        Assert.Equal(["deezer:1", "itunes:2"], muted.References.Select(r => r.Id).ToArray());
        Assert.Equal(2, list.FoundTotal);
        Assert.Equal(5, list.Eligible);
        Assert.Equal(1, list.Counts["explicit"]);
        Assert.Equal(1, list.Counts["failed"]);
        Assert.Equal(1, list.Counts["cleanMaster"]);
        Assert.Equal(0, list.Counts["noReference"]);
    }

    [Fact]
    public async Task A_long_list_is_paged()
    {
        for (var i = 0; i < 5; i++)
            await AddAsync("Artist", $"Song {i}", CleanEditVerdict.CleanMaster);

        var page = await ListAsync(limit: 2, offset: 2);

        Assert.Equal(5, page.FoundTotal);
        Assert.Equal<string?>(["Song 2", "Song 3"], page.Items.Select(i => i.Title));
    }

    [Fact]
    public async Task Managed_clean_edits_report_noProvider_when_no_upgrade_provider_is_configured()
    {
        await AddAsync("Artist", "Managed MP3", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".mp3");

        var list = await ListAsync(providers: []);

        Assert.False(list.HasUpgradeProvider);
        Assert.False(list.HasLosslessUpgradeProvider);
        var item = Assert.Single(list.Items);
        Assert.Equal("noProvider", item.ExplicitVersion?.State);
        Assert.False(item.CanRetry);
    }

    [Fact]
    public async Task Lossy_only_provider_reports_needsLosslessProvider_for_flac_and_waiting_for_mp3()
    {
        await AddAsync("Artist", "A Lossless", CleanEditVerdict.MutedWords, sourceFolder: "/downloads", extension: ".flac");
        await AddAsync("Artist", "B Lossy", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".mp3");

        var list = await ListAsync(providers: [new FakeProvider(lossyOnly: true)]);

        Assert.True(list.HasUpgradeProvider);
        Assert.False(list.HasLosslessUpgradeProvider);
        Assert.Equal(2, list.Items.Count);
        Assert.Equal("needsLosslessProvider", list.Items[0].ExplicitVersion?.State);
        Assert.Equal("FLAC", list.Items[0].ExplicitVersion?.Detail);
        Assert.False(list.Items[0].CanRetry);
        Assert.Equal("waiting", list.Items[1].ExplicitVersion?.State);
        Assert.True(list.Items[1].CanRetry);
    }

    [Fact]
    public async Task Turning_off_automatic_replacement_hides_waiting_lines_while_preserving_active_or_kept()
    {
        await AddAsync("Artist", "A Waiting", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".mp3");
        await AddAsync("Artist", "B Kept", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".mp3", keptClean: true);

        var list = await ListAsync(
            providers: [new FakeProvider(lossyOnly: false)],
            runtimeSettings: new FakeRuntimeSettings(automaticExplicitUpgrades: false));

        Assert.False(list.AutomaticReplacementEnabled);
        Assert.Null(list.Items[0].ExplicitVersion);
        Assert.True(list.Items[0].CanRetry);
        Assert.Equal("kept", list.Items[1].ExplicitVersion?.State);
    }

    [Fact]
    public async Task SetKept_persists_filters_active_and_kept_and_cancels_queued_requests()
    {
        var songId = await AddAsync("Artist", "Intentional Clean", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".mp3");
        await using (var seed = new MusicHoarderDbContext(_options))
        {
            seed.UpgradeRequests.Add(new UpgradeRequest
            {
                SongId = songId,
                OwnerUserId = TestUsers.OwnerId,
                Status = UpgradeRequestStatus.Queued,
                Goal = UpgradeGoal.ExplicitEdition,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using (var db = new MusicHoarderDbContext(_options))
        {
            var res = await CleanEditEndpoints.SetKept(
                songId,
                new CleanEditEndpoints.SetCleanEditKeptRequest(true),
                db,
                CleanEditSettings.Enricher(),
                CleanEditSettings.Slskd(),
                TimeProvider.System,
                CancellationToken.None,
                upgradeProviders: [new FakeProvider(lossyOnly: false)]);
            var body = Assert.IsType<Ok<CleanEditEndpoints.SetCleanEditKeptResponse>>(res).Value!;
            Assert.True(body.Kept);
            Assert.NotNull(body.KeptAtUtc);
            Assert.Equal("kept", body.ExplicitVersion?.State);
            Assert.False(body.CanRetry);
        }

        var active = await ListAsync(kept: false, providers: [new FakeProvider(lossyOnly: false)]);
        Assert.Empty(active.Items);
        Assert.Equal(0, active.ActiveTotal);
        Assert.Equal(1, active.KeptTotal);

        var keptList = await ListAsync(kept: true, providers: [new FakeProvider(lossyOnly: false)]);
        Assert.Single(keptList.Items);
        Assert.True(keptList.Items[0].Kept);

        await using (var verify = new MusicHoarderDbContext(_options))
        {
            var req = await verify.UpgradeRequests.SingleAsync(r => r.SongId == songId);
            Assert.Equal(UpgradeRequestStatus.Cancelled, req.Status);
        }

        await using (var db = new MusicHoarderDbContext(_options))
        {
            var res = await CleanEditEndpoints.SetKept(
                songId,
                new CleanEditEndpoints.SetCleanEditKeptRequest(false),
                db,
                CleanEditSettings.Enricher(),
                CleanEditSettings.Slskd(),
                TimeProvider.System,
                CancellationToken.None,
                upgradeProviders: [new FakeProvider(lossyOnly: false)]);
            var body = Assert.IsType<Ok<CleanEditEndpoints.SetCleanEditKeptResponse>>(res).Value!;
            Assert.False(body.Kept);
            Assert.Null(body.KeptAtUtc);
            Assert.True(body.CanRetry);
        }
    }

    [Fact]
    public async Task Retry_enqueues_manual_explicit_request_for_eligible_song_and_rejects_ineligible_ones()
    {
        var eligibleId = await AddAsync("Artist", "Eligible MP3", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".mp3");
        var losslessId = await AddAsync("Artist", "Ineligible FLAC", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".flac");
        var ownId = await AddAsync("Artist", "Own MP3", CleanEditVerdict.CleanMaster, sourceFolder: "/src", extension: ".mp3");
        var keptId = await AddAsync("Artist", "Kept MP3", CleanEditVerdict.CleanMaster, sourceFolder: "/downloads", extension: ".mp3", keptClean: true);
        var channel = new QualityUpgradeChannel();
        IUpgradeProvider[] lossyOnly = [new FakeProvider(lossyOnly: true)];

        await using (var db = new MusicHoarderDbContext(_options))
        {
            var ok = await CleanEditEndpoints.Retry(
                eligibleId, db, channel, CleanEditSettings.Enricher(), CleanEditSettings.Slskd(),
                TimeProvider.System, CancellationToken.None, upgradeProviders: lossyOnly);
            var accepted = Assert.IsType<Accepted<CleanEditEndpoints.RetryCleanEditResponse>>(ok).Value!;
            Assert.Equal("searching", accepted.ExplicitVersion.State);
            Assert.True(channel.Reader.TryRead(out var queuedId));
            Assert.Equal(accepted.RequestId, queuedId);

            var req = await db.UpgradeRequests.SingleAsync(r => r.Id == accepted.RequestId);
            Assert.Equal(UpgradeGoal.ExplicitEdition, req.Goal);
            Assert.Equal(UpgradeTrigger.Manual, req.Trigger);

            // Second retry while active is rejected with 409.
            var duplicate = await CleanEditEndpoints.Retry(
                eligibleId, db, channel, CleanEditSettings.Enricher(), CleanEditSettings.Slskd(),
                TimeProvider.System, CancellationToken.None, upgradeProviders: lossyOnly);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(duplicate).StatusCode);

            // Lossless on lossy-only provider -> 400.
            var losslessRes = await CleanEditEndpoints.Retry(
                losslessId, db, channel, CleanEditSettings.Enricher(), CleanEditSettings.Slskd(),
                TimeProvider.System, CancellationToken.None, upgradeProviders: lossyOnly);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(losslessRes).StatusCode);

            // Unmanaged file -> 400.
            var ownRes = await CleanEditEndpoints.Retry(
                ownId, db, channel, CleanEditSettings.Enricher(), CleanEditSettings.Slskd(),
                TimeProvider.System, CancellationToken.None, upgradeProviders: lossyOnly);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(ownRes).StatusCode);

            // Kept track -> 409.
            var keptRes = await CleanEditEndpoints.Retry(
                keptId, db, channel, CleanEditSettings.Enricher(), CleanEditSettings.Slskd(),
                TimeProvider.System, CancellationToken.None, upgradeProviders: lossyOnly);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(keptRes).StatusCode);
        }
    }

    private sealed class FakeProvider(bool lossyOnly) : IUpgradeProvider
    {
        public string Name => "fake";
        public bool CanUpgrade(UpgradeFloor floor) => !lossyOnly || floor.Tier < AudioCodecTier.Lossless;
        public Task<DownloadResult> DownloadBetterAsync(DownloadRequest req, UpgradeFloor floor, CancellationToken ct) =>
            Task.FromResult(DownloadResult.Missing("test"));
    }

    private sealed class FakeRuntimeSettings(bool automaticExplicitUpgrades) : IRuntimeSettingsService
    {
        private readonly EffectiveSettings _effective = new(
            true, true, true, true, true, true, false, false, false, false, null,
            AutomaticExplicitUpgradesEnabled: automaticExplicitUpgrades);

        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(_effective);
        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) => Task.FromResult(_effective);
    }
}
