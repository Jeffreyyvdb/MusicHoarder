using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Soulseek;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.StreamingFlac;
using MusicHoarder.Api.Tests.Catalog;
using MusicHoarder.Api.Tests.CleanEdits;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// The whole life of a song wanted while the spotiflac sidecar is up but its gateway refuses it a
/// session: the lossy fallback, the upgrade attempts during the outage, and the lossless swap after it.
/// Everything runs the real services against the sidecar's real JSON; only the HTTP transport, yt-dlp
/// and the scanner's rows are stand-ins.
/// </summary>
public class SpotiflacSessionOutageTests : IDisposable
{
    private const string SessionOutage = """{"status":"unavailable","error":"provider session unavailable"}""";
    private const string NoLosslessSource = """{"status":"not_found","error":"no lossless source"}""";
    private const int SongId = 50;

    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    private readonly string stagingDir = Directory.CreateTempSubdirectory("mh-outage-").FullName;
    private readonly string destinationDir = Directory.CreateTempSubdirectory("mh-outage-dest-").FullName;
    private readonly QualityUpgradeChannel channel = new();
    private Func<string, string> sidecar = _ => SessionOutage;
    private int sidecarCalls;

    public void Dispose()
    {
        Directory.Delete(stagingDir, recursive: true);
        Directory.Delete(destinationDir, recursive: true);
    }

    [Fact]
    public async Task FallbackSong_IsUpgradedOnceTheSessionIsBack_AndThenLeftAlone()
    {
        await using var db = CreateDbContext();
        await DownloadLossyFallbackAsync(db);

        // Still down: the attempt is deferred, and the next sweep does not ask again straight away.
        Assert.Equal(UpgradeRequestStatus.Deferred, await SweepAndProcessAsync(db));
        Assert.Null(await SweepAndProcessAsync(db));
        await AgeRequestsAsync(db, TimeSpan.FromHours(7));
        Assert.Equal(UpgradeRequestStatus.Deferred, await SweepAndProcessAsync(db));

        // Back again: hours later, not after the 30-day cooldown, the same song is offered and delivered.
        await AgeRequestsAsync(db, TimeSpan.FromHours(7));
        sidecar = WriteFlac;
        Assert.Equal(UpgradeRequestStatus.AwaitingIngest, await SweepAndProcessAsync(db));

        var request = await db.UpgradeRequests.SingleAsync(r => r.Status == UpgradeRequestStatus.AwaitingIngest);
        db.Songs.Add(ScannedSong(SongId + 1, request.DownloadedFilePath!, ".flac", bitrate: 900));
        await db.SaveChangesAsync();
        Assert.Equal(1, await CreateMerge(db).SweepAsync(default));

        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(SongId, song.Id);
        Assert.Equal(".flac", song.Extension);
        Assert.Equal(UpgradeRequestStatus.Completed, request.Status);

        song.MarkBuildDone(Path.Combine(destinationDir, "song.flac"));
        await db.SaveChangesAsync();
        await AgeRequestsAsync(db, TimeSpan.FromDays(60));
        Assert.Null(await SweepAndProcessAsync(db));
    }

    [Fact]
    public async Task FallbackSong_ThatSpotiflacDoesNotHave_KeepsItsLossyFile()
    {
        await using var db = CreateDbContext();
        await DownloadLossyFallbackAsync(db);
        sidecar = _ => NoLosslessSource;

        Assert.Equal(UpgradeRequestStatus.NotFound, await SweepAndProcessAsync(db));

        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(".opus", song.Extension);
        Assert.True(File.Exists(song.SourcePath));
        // A real answer, so this one does wait out the long cooldown.
        await AgeRequestsAsync(db, TimeSpan.FromDays(1));
        Assert.Null(await SweepAndProcessAsync(db));
    }

    /// <summary>Runs one wanted song through the download chain during the outage, then stands in for
    /// the scan and library build that follow it.</summary>
    private async Task DownloadLossyFallbackAsync(MusicHoarderDbContext db)
    {
        var item = new WishlistItem
        {
            OwnerUserId = Owner,
            SpotifyTrackId = "4u7EnebtmKWzUH433cf5Qv",
            Artist = "Artist",
            Title = "Song",
            Album = "Album",
            DurationMs = 200_000,
            Status = WishlistItemStatus.Pending,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var lossyPath = Path.Combine(stagingDir, "fallback.opus").Replace('\\', '/');
        await File.WriteAllBytesAsync(lossyPath, new byte[1024]);
        await CreateDownloader(new LossyProvider(lossyPath)).ProcessBatchAsync(db, Owner, default);

        Assert.Equal(1, sidecarCalls);
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
        Assert.Equal("yt-dlp", item.DownloadProvider);
        Assert.Equal("spotiflac", item.FallbackFromProvider);

        var song = ScannedSong(SongId, lossyPath, ".opus", bitrate: 128);
        song.MarkBuildDone(Path.Combine(destinationDir, "song.opus"));
        db.Songs.Add(song);
        item.DownloadedSongId = SongId;
        await db.SaveChangesAsync();
    }

    /// <summary>One automatic sweep and the worker's pass over what it queued. Null when it queued nothing.</summary>
    private async Task<UpgradeRequestStatus?> SweepAndProcessAsync(MusicHoarderDbContext db)
    {
        var sweep = new AutomaticUpgradeSweep(
            db, [CreateSpotiflac()], [], channel, new OwnerLookupService(), EnricherOptions,
            NullLogger<AutomaticUpgradeSweep>.Instance);
        if (await sweep.SweepAsync(default) == 0)
            return null;

        Assert.True(channel.Reader.TryRead(out var requestId));
        await new QualityUpgradeService(
            db, [CreateSpotiflac()], [], new JobManager(), new OwnerLookupService(), EnricherOptions,
            new AcceptingVerifier(), NullLogger<QualityUpgradeService>.Instance).ProcessRequestAsync(requestId, default);
        return (await db.UpgradeRequests.SingleAsync(r => r.Id == requestId)).Status;
    }

    private static async Task AgeRequestsAsync(MusicHoarderDbContext db, TimeSpan by)
    {
        foreach (var request in await db.UpgradeRequests.ToListAsync())
            request.UpdatedAtUtc -= by;
        await db.SaveChangesAsync();
    }

    private string WriteFlac(string acquireBody)
    {
        var stem = JsonDocument.Parse(acquireBody).RootElement.GetProperty("filename_stem").GetString();
        var file = Path.Combine(stagingDir, stem + ".flac");
        File.WriteAllBytes(file, new byte[2048]);
        return JsonSerializer.Serialize(new { status = "ok", file, provider = "tidal" });
    }

    private Microsoft.Extensions.Options.IOptions<MusicEnricherOptions> EnricherOptions =>
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = destinationDir,
            DownloadDirectory = stagingDir,
            DownloadProviders = ["spotiflac", "yt-dlp"],
        });

    private StreamingFlacDownloadProvider CreateSpotiflac()
    {
        var options = new MutableOptionsMonitor<StreamingFlacOptions>(
            new StreamingFlacOptions { SidecarUrl = "http://spotiflac:8000" });
        var http = new HttpClient(new FakeHandler(request =>
        {
            sidecarCalls++;
            using var reader = new StreamReader(request.Content!.ReadAsStream());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sidecar(reader.ReadToEnd()), Encoding.UTF8, "application/json"),
            };
        }));
        return new StreamingFlacDownloadProvider(
            new StreamingFlacSidecarClient(http, options, NullLogger<StreamingFlacSidecarClient>.Instance),
            catalogSearch: null!, // never asked without Spotify credentials
            new NoSpotifyCredentials(),
            options,
            EnricherOptions,
            NullLogger<StreamingFlacDownloadProvider>.Instance);
    }

    private WishlistDownloadProcessor CreateDownloader(IDownloadProvider fallback) => new(
        [CreateSpotiflac(), fallback],
        new DownloadProgressTracker(),
        new FakeMusicVideoDownloader(),
        new MusicVideoChannel(),
        new FakeDownloadArtworkEmbedder(),
        new AudioAssetRegistry(EnricherOptions, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
        TestDownloadedSongRows.Create(),
        EnricherOptions,
        NullLogger<WishlistDownloadProcessor>.Instance);

    private UpgradeMergeService CreateMerge(MusicHoarderDbContext db) => new(
        db, new JobManager(), new OwnerLookupService(), new MusicVideoChannel(),
        new LibraryDestinationCleaner(new System.IO.Abstractions.FileSystem()),
        new MutableOptionsMonitor<SlskdOptions>(new SlskdOptions()), EnricherOptions,
        new AudioAssetRegistry(EnricherOptions, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
        NullLogger<UpgradeMergeService>.Instance);

    private static SongMetadata ScannedSong(int id, string sourcePath, string extension, int bitrate) => new()
    {
        Id = id,
        OwnerUserId = Owner,
        SourcePath = sourcePath,
        FileSizeBytes = new FileInfo(sourcePath).Length,
        FileName = Path.GetFileName(sourcePath),
        Extension = extension,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Fingerprint = "FP" + id,
        Bitrate = bitrate,
        DurationSeconds = 200,
        DurationMs = 200_000,
        Artist = "Artist",
        Title = "Song",
        SpotifyId = "4u7EnebtmKWzUH433cf5Qv",
        EnrichmentStatus = EnrichmentStatus.Matched,
    };

    private static MusicHoarderDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private sealed class LossyProvider(string filePath) : IDownloadProvider
    {
        public string Name => "yt-dlp";

        public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct) =>
            Task.FromResult(DownloadResult.Ok(filePath));
    }

    private sealed class NoSpotifyCredentials : ISpotifyAppCredentialsProvider
    {
        public Task<(string? ClientId, string? ClientSecret)> ResolveAsync(CancellationToken ct = default) =>
            Task.FromResult<(string?, string?)>((null, null));
    }
}
