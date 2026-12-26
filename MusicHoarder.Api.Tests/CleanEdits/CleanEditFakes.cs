using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.CleanEdits;

/// <summary>A decoder that hands back five seconds of silence for any file it can "read".</summary>
internal sealed class SilentDecoder : IMonoDecoder
{
    public Func<string, bool> Unreadable { get; set; } = _ => false;
    public bool FfmpegMissing { get; set; }

    public Task<float[]?> DecodeAsync(string path, CancellationToken ct) => FfmpegMissing
        ? throw new FfmpegNotFoundException("ffmpeg", new System.ComponentModel.Win32Exception())
        : Task.FromResult(Unreadable(path) ? null : new float[BandSpectrogram.SampleRate * 5]);
}

internal sealed class ScriptedReferences : IEditionReferenceClient
{
    private readonly TaskCompletionSource _asked = new();
    public int Lookups;
    public bool Incomplete;
    public TaskCompletionSource? Block;
    public System.Collections.Concurrent.ConcurrentQueue<ReferenceQuery> Asked { get; } = new();

    public Task WaitUntilAskedAsync() => _asked.Task;

    public async Task<ReferenceLookup> FindAsync(ReferenceQuery query, CancellationToken ct)
    {
        Interlocked.Increment(ref Lookups);
        Asked.Enqueue(query);
        _asked.TrySetResult();
        if (Block is not null)
            await Block.Task.WaitAsync(ct);
        return new ReferenceLookup([], Incomplete);
    }

    public Task<byte[]?> DownloadPreviewAsync(string url, CancellationToken ct) => Task.FromResult<byte[]?>(null);
}

internal sealed class Lifetime(CancellationToken stopping) : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => stopping;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() { }
}

/// <summary>Takes every download for the explicit original.</summary>
internal sealed class AcceptingVerifier : IExplicitEditionVerifier
{
    public Task<string?> RejectReasonAsync(SongMetadata song, CleanEditVerdict found, string path, CancellationToken ct) =>
        Task.FromResult<string?>(null);
}

internal sealed class FakeUpgradeProvider(bool lossyOnly) : IUpgradeProvider
{
    public string Name => "fake";
    public bool CanUpgrade(UpgradeFloor floor) => !lossyOnly || floor.Tier < AudioCodecTier.Lossless;
    public Task<DownloadResult> DownloadBetterAsync(DownloadRequest req, UpgradeFloor floor, CancellationToken ct) =>
        Task.FromResult(DownloadResult.Missing("test"));
}

internal static class CleanEditSettings
{
    public static IOptions<MusicEnricherOptions> Enricher(string downloads = "/downloads", bool automatic = true) =>
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dst",
            DownloadDirectory = downloads,
            DownloadProviders = ["fake"],
            EnableAutomaticExplicitUpgrades = automatic,
        });

    public static IOptionsMonitor<SlskdOptions> Slskd() => new MutableOptionsMonitor<SlskdOptions>(new());
}
