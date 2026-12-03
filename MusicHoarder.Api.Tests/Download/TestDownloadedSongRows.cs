using System.IO.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>The real row writer over the real tag reader, for tests that download real audio files.</summary>
internal static class TestDownloadedSongRows
{
    public static DownloadedSongRows Create() => new(
        new FileScanner(new FileSystem(), new NoFpcalc(), NullLogger<FileScanner>.Instance),
        new CoverArtResolver(new FileSystem(), new TagLibEmbeddedPictureReader(NullLogger<TagLibEmbeddedPictureReader>.Instance)));

    private sealed class NoFpcalc : IFpcalcService
    {
        public Task<FpcalcOutcome> GetFingerprintAsync(string filePath, int? maxLengthSeconds = null, CancellationToken ct = default) =>
            Task.FromResult(FpcalcOutcome.Failure("tag-only scans never fingerprint"));
    }
}
