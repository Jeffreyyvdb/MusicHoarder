using System.IO.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Scanner;

/// <summary>
/// Covers the scanner's embedded-artwork detection. TagLib reads the real disk, so these use temp
/// copies of the committed silent fixtures with pictures seeded in-test.
/// </summary>
public class FileScannerTests : IDisposable
{
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private readonly List<string> tempFiles = [];

    [Fact]
    public async Task ScanFile_SetsHasCoverArt_WhenEmbeddedPicturePresent()
    {
        var path = CopyFixture("silence.mp3");
        using (var seed = TagLib.File.Create(path))
        {
            seed.Tag.Pictures =
            [
                new TagLib.Picture(new TagLib.ByteVector(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 }))
                {
                    MimeType = "image/png",
                    Type = TagLib.PictureType.FrontCover,
                }
            ];
            seed.Save();
        }

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.True(metadata!.HasCoverArt);
    }

    [Fact]
    public async Task ScanFile_LeavesHasCoverArtFalse_WhenNoEmbeddedPicture()
    {
        var path = CopyFixture("silence.mp3");

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.False(metadata!.HasCoverArt);
    }

    [Fact]
    public async Task ScanFile_SeedsAcquiredAt_FromFileMtime_WhenOlderThanTheScan()
    {
        // A file that's been sitting on disk for years is acquired then, not at first scan — otherwise
        // an initial bulk import collapses the whole back catalogue into one instant.
        var path = CopyFixture("silence.mp3");
        var mtime = new DateTime(2019, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, mtime);

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.Equal(mtime, metadata!.AcquiredAtUtc);
        Assert.True(metadata.IndexedAtUtc > mtime);
    }

    [Fact]
    public async Task ScanFile_SeedsAcquiredAt_FromScanTime_WhenMtimeIsInTheFuture()
    {
        var path = CopyFixture("silence.mp3");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(30));

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.Equal(metadata!.IndexedAtUtc, metadata.AcquiredAtUtc);
    }

    [Fact]
    public async Task ScanFile_ReadsReplayGainTags_FromFlac_WithoutModifyingFile()
    {
        var path = CopyFixture("silence.flac");
        using (var seed = TagLib.File.Create(path))
        {
            seed.Tag.ReplayGainTrackGain = -6.42;
            seed.Tag.ReplayGainTrackPeak = 0.988123;
            seed.Tag.ReplayGainAlbumGain = -7.15;
            seed.Tag.ReplayGainAlbumPeak = 0.9995;
            seed.Save();
        }
        var bytesBefore = await File.ReadAllBytesAsync(path);

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.Equal(-6.42, metadata!.ReplayGainTrackGain);
        Assert.Equal(0.988123, metadata.ReplayGainTrackPeak);
        Assert.Equal(-7.15, metadata.ReplayGainAlbumGain);
        Assert.Equal(0.9995, metadata.ReplayGainAlbumPeak);
        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ScanFile_ReadsReplayGainTags_FromMp3()
    {
        var path = CopyFixture("silence.mp3");
        using (var seed = TagLib.File.Create(path))
        {
            seed.Tag.ReplayGainTrackGain = 2.35;
            seed.Tag.ReplayGainTrackPeak = 0.712345;
            seed.Tag.ReplayGainAlbumGain = -1.25;
            seed.Tag.ReplayGainAlbumPeak = 0.95;
            seed.Save();
        }

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.Equal(2.35, metadata!.ReplayGainTrackGain);
        Assert.Equal(0.712345, metadata.ReplayGainTrackPeak);
        Assert.Equal(-1.25, metadata.ReplayGainAlbumGain);
        Assert.Equal(0.95, metadata.ReplayGainAlbumPeak);
    }

    [Fact]
    public async Task ScanFile_ReadsReplayGainTags_FromM4aAppleFreeformAtoms()
    {
        var path = CopyFixture("silence.m4a");
        using (var seed = TagLib.File.Create(path))
        {
            var apple = Assert.IsType<TagLib.Mpeg4.AppleTag>(seed.GetTag(TagLib.TagTypes.Apple, create: true));
            apple.SetDashBox("com.apple.iTunes", "replaygain_track_gain", "-5.25 dB");
            apple.SetDashBox("com.apple.iTunes", "replaygain_track_peak", "0.941200");
            apple.SetDashBox("com.apple.iTunes", "replaygain_album_gain", "-4.80 dB");
            apple.SetDashBox("com.apple.iTunes", "replaygain_album_peak", "0.991000");
            seed.Save();
        }

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.Equal(-5.25, metadata!.ReplayGainTrackGain);
        Assert.Equal(0.9412, metadata.ReplayGainTrackPeak);
        Assert.Equal(-4.8, metadata.ReplayGainAlbumGain);
        Assert.Equal(0.991, metadata.ReplayGainAlbumPeak);
    }

    [Fact]
    public async Task ScanFile_ReadsR128Tags_FromOpus_ConvertedToReplayGainReference()
    {
        var path = CopyFixture("silence.opus");
        using (var seed = TagLib.File.Create(path))
        {
            var xiph = Assert.IsType<TagLib.Ogg.XiphComment>(seed.GetTag(TagLib.TagTypes.Xiph, create: true));
            // Q7.8 fixed-point relative to -23 LUFS: -2560 / 256 = -10.0 dB => -5.0 dB at -18 LUFS.
            xiph.SetField("R128_TRACK_GAIN", "-2560");
            // -1792 / 256 = -7.0 dB => -2.0 dB at -18 LUFS.
            xiph.SetField("R128_ALBUM_GAIN", "-1792");
            seed.Save();
        }

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.Equal(-5.0, metadata!.ReplayGainTrackGain);
        Assert.Null(metadata.ReplayGainTrackPeak);
        Assert.Equal(-2.0, metadata.ReplayGainAlbumGain);
        Assert.Null(metadata.ReplayGainAlbumPeak);
    }

    [Fact]
    public async Task ScanFile_LeavesReplayGainFieldsNull_WhenUntagged()
    {
        var path = CopyFixture("silence.flac");

        var metadata = await CreateScanner().ScanFileAsync(path, tagsOnly: true);

        Assert.NotNull(metadata);
        Assert.Null(metadata!.ReplayGainTrackGain);
        Assert.Null(metadata.ReplayGainTrackPeak);
        Assert.Null(metadata.ReplayGainAlbumGain);
        Assert.Null(metadata.ReplayGainAlbumPeak);
    }

    private static FileScanner CreateScanner() =>
        new(new FileSystem(), new NullFpcalcService(), NullLogger<FileScanner>.Instance);

    private string CopyFixture(string fixtureName)
    {
        var source = Path.Combine(FixtureDir, fixtureName);
        var dest = Path.Combine(
            Path.GetTempPath(),
            $"mh-scantest-{Guid.NewGuid():N}{Path.GetExtension(fixtureName)}");
        File.Copy(source, dest, overwrite: true);
        tempFiles.Add(dest);
        return dest;
    }

    public void Dispose()
    {
        foreach (var f in tempFiles)
        {
            try { File.Delete(f); } catch { /* best effort */ }
        }
    }

    // tagsOnly scans never call fpcalc; this just satisfies the dependency.
    private sealed class NullFpcalcService : IFpcalcService
    {
        public Task<FpcalcOutcome> GetFingerprintAsync(string filePath, int? maxLengthSeconds = null, CancellationToken ct = default) =>
            Task.FromResult(FpcalcOutcome.Failure("test"));
    }
}
