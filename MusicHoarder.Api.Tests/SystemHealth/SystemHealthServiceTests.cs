using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Soulseek;
using MusicHoarder.Api.Storage;
using MusicHoarder.Api.SystemHealth;

namespace MusicHoarder.Api.Tests.SystemHealth;

public class SystemHealthServiceTests
{
    [Fact]
    public async Task Binary_probe_timeout_is_reported_as_error_with_remediation()
    {
        var runner = new FakeBinaryProbeRunner((binary, _) =>
        {
            if (binary == "fpcalc")
                return new BinaryProbeResult(false, TimedOut: true, null, "Timed out after 3000ms.");
            return new BinaryProbeResult(true, false, $"{binary} version 1.0.0", null);
        });

        var svc = CreateService(runner: runner);
        var report = await svc.GetReportAsync();

        var fpcalc = Assert.Single(report.Checks, c => c.Id == "fpcalc");
        Assert.Equal("error", fpcalc.Status);
        Assert.Equal("Timed out", fpcalc.StatusLabel);
        Assert.NotNull(fpcalc.Remediation);
        Assert.Equal("error", report.OverallStatus);
    }

    [Fact]
    public async Task ProcessBinaryProbeRunner_enforces_short_timeout_on_hung_command()
    {
        var runner = new ProcessBinaryProbeRunner();
        var (file, args) = OperatingSystem.IsWindows()
            ? ("cmd", "/c ping -n 6 127.0.0.1 >nul")
            : ("/bin/sh", "-c \"sleep 5\"");

        var result = await runner.ProbeAsync(file, args, TimeSpan.FromMilliseconds(150));

        Assert.False(result.Found);
        Assert.True(result.TimedOut);
        Assert.Contains("Timed out", result.Error ?? string.Empty);
    }

    [Fact]
    public async Task Health_report_is_cached_for_ttl_and_refreshed_on_forceRefresh()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero));
        var runner = new FakeBinaryProbeRunner((binary, _) =>
            new BinaryProbeResult(true, false, $"{binary} version 1.5.1", null));

        var svc = CreateService(runner: runner, time: time, cacheTtl: TimeSpan.FromSeconds(30));

        var first = await svc.GetReportAsync(forceRefresh: false);
        Assert.False(first.Cached);
        Assert.Equal(3, runner.Calls); // fpcalc, ffmpeg, yt-dlp

        var second = await svc.GetReportAsync(forceRefresh: false);
        Assert.True(second.Cached);
        Assert.Equal(3, runner.Calls);

        var forced = await svc.GetReportAsync(forceRefresh: true);
        Assert.False(forced.Cached);
        Assert.Equal(6, runner.Calls);

        time.Advance(TimeSpan.FromSeconds(31));
        var afterExpiry = await svc.GetReportAsync(forceRefresh: false);
        Assert.False(afterExpiry.Cached);
        Assert.Equal(9, runner.Calls);
    }

    [Fact]
    public async Task Reports_startup_warnings_and_download_directory_warning_when_empty()
    {
        var enricher = new MusicEnricherOptions
        {
            SourceDirectory = "/music/source",
            DestinationDirectory = "/music/dest",
            EnableWishlistDownloads = true,
            DownloadDirectory = "",
            EnableAcoustIdProvider = true,
            AcoustIdApiKey = "",
        };

        var svc = CreateService(enricher: enricher, isConsoleFallback: true);
        var report = await svc.GetReportAsync();

        var dlCheck = Assert.Single(report.Checks, c => c.Id == "download-directory");
        Assert.Equal("warning", dlCheck.Status);
        Assert.Contains("DownloadDirectory is empty", dlCheck.Message ?? string.Empty);
        Assert.NotNull(dlCheck.Remediation);

        Assert.Contains(report.StartupWarnings, w => w.Id == "empty-download-directory");
        Assert.Contains(report.StartupWarnings, w => w.Id == "magic-link-console-fallback");
        Assert.Contains(report.StartupWarnings, w => w.Id == "missing-acoustid-key");
        Assert.Equal("warning", report.OverallStatus);
    }

    [Fact]
    public async Task Slskd_probe_sanitizes_url_credentials_and_reports_connected()
    {
        var tempDir = Directory.CreateTempSubdirectory("mh-slskd-test-");
        try
        {
            var slskd = new SlskdOptions
            {
                BaseUrl = "http://user:supersecret@slskd:5030",
                ApiKey = "slskd_super_secret_key",
                DownloadsDirectory = tempDir.FullName,
            };
            var client = new FakeSlskdClient(new SlskdApplicationState("Connected, LoggedIn", "0.22.3"));
            var svc = CreateService(slskd: slskd, slskdClient: client);

            var report = await svc.GetReportAsync();
            var check = Assert.Single(report.Checks, c => c.Id == "slskd");

            Assert.Equal("pass", check.Status);
            Assert.Equal("Connected", check.StatusLabel);
            Assert.Equal("http://slskd:5030", check.Detail);
            Assert.DoesNotContain("supersecret", check.Detail ?? string.Empty);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Mounts_check_warns_on_low_disk_space_and_errors_when_unreachable()
    {
        var lowSpaceProbe = new FakeVolumeProbe(new VolumeCapacity(
            TotalBytes: 100L * 1024 * 1024 * 1024,
            FreeBytes: 2L * 1024 * 1024 * 1024,
            DeviceId: "1:1"));

        var svcLow = CreateService(volumeProbe: lowSpaceProbe);
        var lowReport = await svcLow.GetReportAsync();
        var lowCheck = Assert.Single(lowReport.Checks, c => c.Id == "mounts");
        Assert.Equal("warning", lowCheck.Status);
        Assert.Contains("2.0 GB free", lowCheck.Detail ?? string.Empty);

        var offlineDir = new FakeDirectoryAvailability(new DirectoryAvailabilitySnapshot(
            SourceAvailable: false,
            DestinationAvailable: true,
            SourceDirectory: "/music/source",
            DestinationDirectory: "/music/dest",
            CheckedAtUtc: DateTime.UtcNow));

        var svcOffline = CreateService(directoryAvailability: offlineDir);
        var offlineReport = await svcOffline.GetReportAsync();
        var offlineCheck = Assert.Single(offlineReport.Checks, c => c.Id == "mounts");
        Assert.Equal("error", offlineCheck.Status);
        Assert.NotNull(offlineCheck.Remediation);
    }

    private static SystemHealthService CreateService(
        IBinaryProbeRunner? runner = null,
        IDirectoryAvailability? directoryAvailability = null,
        IStorageVolumeProbe? volumeProbe = null,
        ISlskdClient? slskdClient = null,
        MusicEnricherOptions? enricher = null,
        SlskdOptions? slskd = null,
        QualityGradingOptions? quality = null,
        bool isConsoleFallback = false,
        TimeProvider? time = null,
        TimeSpan? cacheTtl = null)
    {
        runner ??= new FakeBinaryProbeRunner((binary, _) =>
            new BinaryProbeResult(true, false, $"{binary} version 1.5.1", null));
        directoryAvailability ??= new FakeDirectoryAvailability(new DirectoryAvailabilitySnapshot(
            SourceAvailable: true,
            DestinationAvailable: true,
            SourceDirectory: "/music/source",
            DestinationDirectory: "/music/dest",
            CheckedAtUtc: DateTime.UtcNow));
        volumeProbe ??= new FakeVolumeProbe(new VolumeCapacity(
            TotalBytes: 2L * 1024 * 1024 * 1024 * 1024,
            FreeBytes: 1_500L * 1024 * 1024 * 1024,
            DeviceId: "1:1"));
        slskdClient ??= new FakeSlskdClient(null);
        enricher ??= new MusicEnricherOptions
        {
            SourceDirectory = "/music/source",
            DestinationDirectory = "/music/dest",
            AcoustIdApiKey = "configured-key",
            EnableWishlistDownloads = false,
        };
        slskd ??= new SlskdOptions();
        quality ??= new QualityGradingOptions { Enabled = false };

        return new SystemHealthService(
            runner,
            directoryAvailability,
            volumeProbe,
            slskdClient,
            new FakeMagicLinkSender(isConsoleFallback),
            new StaticOptionsMonitor<MusicEnricherOptions>(enricher),
            new StaticOptionsMonitor<SlskdOptions>(slskd),
            new StaticOptionsMonitor<QualityGradingOptions>(quality),
            time,
            cacheTtl);
    }

    private sealed class FakeBinaryProbeRunner(Func<string, string, BinaryProbeResult> handler) : IBinaryProbeRunner
    {
        private int _calls;
        public int Calls => _calls;

        public Task<BinaryProbeResult> ProbeAsync(string binaryPath, string arguments, TimeSpan timeout, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(handler(binaryPath, arguments));
        }
    }

    private sealed class FakeDirectoryAvailability(DirectoryAvailabilitySnapshot snapshot) : IDirectoryAvailability
    {
        public DirectoryAvailabilitySnapshot Current => snapshot;
        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    private sealed class FakeVolumeProbe(VolumeCapacity? capacity) : IStorageVolumeProbe
    {
        public VolumeCapacity? Probe(string directoryPath) => capacity;
    }

    private sealed class FakeSlskdClient(SlskdApplicationState? state) : ISlskdClient
    {
        public Task<SlskdSearchState?> StartSearchAsync(string searchText, CancellationToken ct) => Task.FromResult<SlskdSearchState?>(null);
        public Task<SlskdSearchState?> GetSearchAsync(Guid searchId, CancellationToken ct) => Task.FromResult<SlskdSearchState?>(null);
        public Task<IReadOnlyList<SlskdSearchResponse>> GetSearchResponsesAsync(Guid searchId, CancellationToken ct) => Task.FromResult<IReadOnlyList<SlskdSearchResponse>>([]);
        public Task<bool> EnqueueDownloadAsync(string username, string filename, long size, CancellationToken ct) => Task.FromResult(false);
        public Task<IReadOnlyList<SlskdTransfer>> GetDownloadsAsync(string username, CancellationToken ct) => Task.FromResult<IReadOnlyList<SlskdTransfer>>([]);
        public Task CancelDownloadAsync(string username, string transferId, bool remove, CancellationToken ct) => Task.CompletedTask;
        public Task<SlskdApplicationState?> GetApplicationStateAsync(CancellationToken ct) => Task.FromResult(state);
    }

    private sealed class FakeMagicLinkSender(bool isConsoleFallback) : IMagicLinkSender
    {
        public bool IsConsoleFallback => isConsoleFallback;
        public Task<LinkDelivery> SendAsync(User user, string magicLinkUrl, CancellationToken ct = default) => Task.FromResult(LinkDelivery.Console);
        public Task<LinkDelivery> SendInviteAsync(User inviter, string inviteeEmail, string inviteUrl, CancellationToken ct = default) => Task.FromResult(LinkDelivery.Console);
        public Task<LinkDelivery> SendAccountDeletedAsync(Guid userId, string email, CancellationToken ct = default) => Task.FromResult(LinkDelivery.Console);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
