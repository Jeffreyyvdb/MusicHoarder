using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Soulseek;

namespace MusicHoarder.Api.Tests.Soulseek;

public class SlskdDownloadProviderTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _slskdDownloadsDir;
    private readonly string _destinationDir;

    public SlskdDownloadProviderTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "mh-slskd-provider-tests-" + Guid.NewGuid().ToString("N"));
        _slskdDownloadsDir = Path.Combine(_rootDir, "slskd-downloads");
        _destinationDir = Path.Combine(_rootDir, "staging");
        Directory.CreateDirectory(_slskdDownloadsDir);
        Directory.CreateDirectory(_destinationDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
            Directory.Delete(_rootDir, recursive: true);
    }

    [Fact]
    public async Task DownloadAsync_WhenUnconfigured_ReturnsMissingWithoutSearching()
    {
        var client = new FakeSlskdClient();
        var provider = CreateProvider(client, new SlskdOptions());

        var result = await provider.DownloadAsync(Request(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NotFound);
        Assert.Equal("slskd not configured", result.Error);
        Assert.Empty(client.SearchQueries);
    }

    [Fact]
    public async Task DownloadBetterAsync_WhenUnconfigured_ReturnsMissingWithoutSearching()
    {
        var client = new FakeSlskdClient();
        var provider = CreateProvider(client, new SlskdOptions());
        var floor = new UpgradeFloor(AudioCodecTier.Lossy, AudioQuality.Score(".mp3", 192), 200_000);

        var result = await provider.DownloadBetterAsync(Request(), floor, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NotFound);
        Assert.Equal("slskd not configured", result.Error);
        Assert.Empty(client.SearchQueries);
    }

    [Fact]
    public async Task DownloadAsync_AlbumFallback_SearchesAlbumWhenPrimaryYieldsNoCandidates()
    {
        var client = new FakeSlskdClient();
        var file = RemoteFile(@"Music\Dark Side\01 - Time.flac", size: 2048, bitRate: 1000);
        client.SearchResponsesByQuery["pink floyd time"] = [];
        client.SearchResponsesByQuery["pink floyd dark side"] = [Response("peer-a", file)];
        client.OnEnqueue = (_, remotePath, size) =>
        {
            WriteCompletedFile(remotePath, size);
            return true;
        };

        var logger = new RecordingLogger<SlskdDownloadProvider>();
        var provider = CreateProvider(client, ConfiguredOptions(), logger);

        var result = await provider.DownloadAsync(
            Request(artist: "Pink Floyd", title: "Time", album: "Dark Side"),
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.FilePath);
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal(["pink floyd time", "pink floyd dark side"], client.SearchQueries);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("slskd downloaded"));
    }

    [Fact]
    public async Task DownloadAsync_NoCandidatesAndNoAlbum_LogsAndReturnsMissing()
    {
        var client = new FakeSlskdClient();
        var logger = new RecordingLogger<SlskdDownloadProvider>();
        var provider = CreateProvider(client, ConfiguredOptions(), logger);

        var result = await provider.DownloadAsync(Request(album: null), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NotFound);
        Assert.Equal("no acceptable Soulseek result", result.Error);
        Assert.Single(client.SearchQueries);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information && e.Message.Contains("slskd found no acceptable candidate"));
    }

    [Fact]
    public async Task DownloadBetterAsync_FiltersStrictlyBetterAndStaysQuietWhenNoneQualify()
    {
        var client = new FakeSlskdClient();
        var equalMp3 = RemoteFile(@"Music\01 - Song.mp3", size: 1024, bitRate: 320);
        client.SearchResponsesByQuery["artist song"] = [Response("peer-mp3", equalMp3)];

        var logger = new RecordingLogger<SlskdDownloadProvider>();
        var provider = CreateProvider(client, ConfiguredOptions(), logger);
        var flacFloor = new UpgradeFloor(AudioCodecTier.Lossless, AudioQuality.Score(".flac", 900), 200_000);

        var result = await provider.DownloadBetterAsync(Request(), flacFloor, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NotFound);
        Assert.Equal("no strictly better copy found on Soulseek", result.Error);
        Assert.Empty(client.EnqueuedPeers);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task DownloadBetterAsync_AlbumFallbackAndStrictlyBetterCandidate_DownloadsUpgrade()
    {
        var client = new FakeSlskdClient();
        var weakMp3 = RemoteFile(@"Music\01 - Song.mp3", size: 1024, bitRate: 256);
        var betterFlac = RemoteFile(@"Music\01 - Song.flac", size: 4096, bitRate: 1100);
        client.SearchResponsesByQuery["artist song"] = [];
        client.SearchResponsesByQuery["artist album"] =
        [
            Response("peer-lossy", weakMp3),
            Response("peer-flac", betterFlac),
        ];
        client.OnEnqueue = (_, remotePath, size) =>
        {
            WriteCompletedFile(remotePath, size);
            return true;
        };

        var logger = new RecordingLogger<SlskdDownloadProvider>();
        var provider = CreateProvider(client, ConfiguredOptions(), logger);
        var lossyFloor = new UpgradeFloor(AudioCodecTier.Lossy, AudioQuality.Score(".mp3", 320), 200_000);

        var result = await provider.DownloadBetterAsync(Request(), lossyFloor, CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.FilePath);
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal(["artist song", "artist album"], client.SearchQueries);
        Assert.Equal(["peer-flac"], client.EnqueuedPeers);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information && e.Message.Contains("slskd upgrade candidate"));
    }

    [Fact]
    public async Task DownloadAsync_RetriesNextCandidateAndBoundsByMaxCandidateAttempts()
    {
        var client = new FakeSlskdClient();
        var f1 = RemoteFile(@"Music\01 - Song.flac", size: 4000, bitRate: 1000);
        var f2 = RemoteFile(@"Music\01 - Song.flac", size: 3900, bitRate: 1000);
        var f3 = RemoteFile(@"Music\01 - Song.flac", size: 3800, bitRate: 1000);
        client.SearchResponsesByQuery["artist song"] =
        [
            Response("peer-1", f1, uploadSpeed: 300),
            Response("peer-2", f2, uploadSpeed: 200),
            Response("peer-3", f3, uploadSpeed: 100),
        ];
        client.OnEnqueue = (_, _, _) => false;

        var opts = ConfiguredOptions();
        opts.MaxCandidateAttempts = 2;
        var provider = CreateProvider(client, opts);

        var result = await provider.DownloadAsync(Request(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NotFound);
        Assert.Equal(["peer-1", "peer-2"], client.EnqueuedPeers);
        Assert.Equal("peer peer-2 rejected the download request", result.Error);
    }

    [Fact]
    public async Task DownloadAsync_ClampsNonPositiveMaxCandidateAttemptsToOne()
    {
        var client = new FakeSlskdClient();
        var file = RemoteFile(@"Music\01 - Song.flac", size: 2048, bitRate: 1000);
        client.SearchResponsesByQuery["artist song"] = [Response("peer-1", file)];
        client.OnEnqueue = (_, _, _) => false;

        var opts = ConfiguredOptions();
        opts.MaxCandidateAttempts = 0;
        var provider = CreateProvider(client, opts);

        var result = await provider.DownloadAsync(Request(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NotFound);
        Assert.Equal(["peer-1"], client.EnqueuedPeers);
    }

    [Fact]
    public async Task DownloadAsync_And_DownloadBetterAsync_PropagateOperationCanceledException()
    {
        var client = new FakeSlskdClient
        {
            SearchException = new OperationCanceledException("canceled"),
        };
        var provider = CreateProvider(client, ConfiguredOptions());
        var floor = new UpgradeFloor(AudioCodecTier.Lossy, AudioQuality.Score(".mp3", 192), 200_000);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => provider.DownloadAsync(Request(), new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => provider.DownloadBetterAsync(Request(), floor, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task DownloadAsync_And_DownloadBetterAsync_ReportAnUnreachableSlskdAsUnavailable()
    {
        var client = new FakeSlskdClient
        {
            SearchException = new HttpRequestException("slskd unreachable"),
        };
        var logger = new RecordingLogger<SlskdDownloadProvider>();
        var provider = CreateProvider(client, ConfiguredOptions(), logger);
        var floor = new UpgradeFloor(AudioCodecTier.Lossy, AudioQuality.Score(".mp3", 192), 200_000);

        var downloadResult = await provider.DownloadAsync(Request(), CancellationToken.None);
        var upgradeResult = await provider.DownloadBetterAsync(Request(), floor, CancellationToken.None);

        Assert.False(downloadResult.Success);
        Assert.False(downloadResult.NotFound);
        Assert.True(downloadResult.Unavailable);
        Assert.Equal("slskd unreachable", downloadResult.Error);

        Assert.False(upgradeResult.Success);
        Assert.False(upgradeResult.NotFound);
        Assert.True(upgradeResult.Unavailable);
        Assert.Equal("slskd unreachable", upgradeResult.Error);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("slskd download failed"));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("slskd upgrade search failed"));
    }

    [Fact]
    public async Task DownloadBetterAsync_ForACleanEdit_SkipsLabelledCleanFilesAndMovesOnWhenACopyIsTurnedDown()
    {
        const string labelledClean = @"music\Album (Clean)\Song (Clean).flac";
        const string unlabelled = @"music\Album\Song.flac";
        const string labelledExplicit = @"music\Album [Explicit]\Song.flac";
        var client = new FakeSlskdClient();
        client.SearchResponsesByQuery[SlskdDownloadProvider.BuildSearchQuery("Artist", "Song")] =
        [
            Response("peer-clean", RemoteFile(labelledClean, 3_000, 1_411)),
            Response("peer-plain", RemoteFile(unlabelled, 2_000, 1_000)),
            Response("peer-explicit", RemoteFile(labelledExplicit, 1_000, 700)),
        ];
        client.OnEnqueue = (_, filename, size) =>
        {
            WriteCompletedFile(filename, size);
            return true;
        };
        var provider = CreateProvider(client, ConfiguredOptions());
        var checkedFiles = new List<string>();
        var floor = new UpgradeFloor(AudioCodecTier.Lossless, AudioQuality.Score(".flac", 1_200), 200_000,
            (path, _) =>
            {
                checkedFiles.Add(path);
                return Task.FromResult(checkedFiles.Count == 1 ? "also clean" : null);
            });

        var result = await provider.DownloadBetterAsync(Request(), floor, CancellationToken.None);

        Assert.Equal(["peer-explicit", "peer-plain"], client.EnqueuedPeers);
        Assert.True(result.Success);
        Assert.Equal(checkedFiles[1], result.FilePath);
    }

    private SlskdDownloadProvider CreateProvider(
        FakeSlskdClient client,
        SlskdOptions options,
        ILogger<SlskdDownloadProvider>? logger = null)
    {
        var monitor = new StaticMonitor<SlskdOptions>(options);
        var fetcher = new SlskdFileFetcher(client, monitor, NullLogger<SlskdFileFetcher>.Instance);
        return new SlskdDownloadProvider(fetcher, monitor, logger ?? NullLogger<SlskdDownloadProvider>.Instance);
    }

    private SlskdOptions ConfiguredOptions() => new()
    {
        Enabled = true,
        BaseUrl = "http://slskd:5030",
        ApiKey = "test-key",
        DownloadsDirectory = _slskdDownloadsDir,
        SearchPollIntervalMs = 0,
        TransferPollIntervalSeconds = 0,
        DownloadTimeoutSeconds = 30,
        MaxCandidateAttempts = 3,
    };

    private DownloadRequest Request(string artist = "Artist", string title = "Song", string? album = "Album") =>
        new(artist, title, album, Isrc: null, DurationMs: 200_000, DestinationDirectory: _destinationDir);

    private static SlskdFile RemoteFile(string filename, long size, int? bitRate, int? length = 200) =>
        new(filename, size, bitRate, length, Extension: null);

    private static SlskdSearchResponse Response(
        string username,
        SlskdFile file,
        bool hasFreeSlot = true,
        int queueLength = 0,
        long uploadSpeed = 100) =>
        new(username, hasFreeSlot, queueLength, uploadSpeed, [file]);

    private void WriteCompletedFile(string remotePath, long size)
    {
        var leaf = new SlskdFile(remotePath, size, null, null, null).RemoteLeafName;
        var nestedDir = Path.Combine(_slskdDownloadsDir, "peer-folder");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllBytes(Path.Combine(nestedDir, leaf), new byte[size]);
    }

    private sealed class FakeSlskdClient : ISlskdClient
    {
        private readonly Dictionary<Guid, string> _queriesById = [];
        private readonly Dictionary<string, List<SlskdTransfer>> _transfersByUser = new(StringComparer.Ordinal);

        public List<string> SearchQueries { get; } = [];
        public List<string> EnqueuedPeers { get; } = [];
        public Dictionary<string, IReadOnlyList<SlskdSearchResponse>> SearchResponsesByQuery { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public Exception? SearchException { get; set; }
        public Func<string, string, long, bool>? OnEnqueue { get; set; }

        public Task<SlskdSearchState?> StartSearchAsync(string searchText, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (SearchException is not null)
                throw SearchException;

            SearchQueries.Add(searchText);
            var id = Guid.NewGuid();
            _queriesById[id] = searchText;
            return Task.FromResult<SlskdSearchState?>(new SlskdSearchState(id, "Completed", searchText, 1, 1));
        }

        public Task<SlskdSearchState?> GetSearchAsync(Guid searchId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var query = _queriesById.GetValueOrDefault(searchId);
            return Task.FromResult<SlskdSearchState?>(new SlskdSearchState(searchId, "Completed", query, 1, 1));
        }

        public Task<IReadOnlyList<SlskdSearchResponse>> GetSearchResponsesAsync(Guid searchId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var query = _queriesById[searchId];
            return Task.FromResult(SearchResponsesByQuery.GetValueOrDefault(query) ?? []);
        }

        public Task<bool> EnqueueDownloadAsync(string username, string filename, long size, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnqueuedPeers.Add(username);
            var accepted = OnEnqueue?.Invoke(username, filename, size) ?? true;
            if (accepted)
            {
                if (!_transfersByUser.TryGetValue(username, out var list))
                {
                    list = [];
                    _transfersByUser[username] = list;
                }
                list.Add(new SlskdTransfer(Guid.NewGuid().ToString("N"), username, filename, size, "Completed, Succeeded", size));
            }
            return Task.FromResult(accepted);
        }

        public Task<IReadOnlyList<SlskdTransfer>> GetDownloadsAsync(string username, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<SlskdTransfer> transfers = _transfersByUser.TryGetValue(username, out var list) ? list : [];
            return Task.FromResult(transfers);
        }

        public Task CancelDownloadAsync(string username, string transferId, bool remove, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<SlskdApplicationState?> GetApplicationStateAsync(CancellationToken ct) =>
            Task.FromResult<SlskdApplicationState?>(new SlskdApplicationState("Connected, LoggedIn", "0.0.0"));
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
