using MusicHoarder.Api.Audio;

namespace MusicHoarder.Api.Tests.Audio;

public class AudioQualityTests
{
    [Theory]
    [InlineData(".flac", AudioCodecTier.Lossless)]
    [InlineData(".FLAC", AudioCodecTier.Lossless)]
    [InlineData(".wav", AudioCodecTier.LosslessUncompressed)]
    [InlineData(".aiff", AudioCodecTier.LosslessUncompressed)]
    [InlineData(".mp3", AudioCodecTier.Lossy)]
    [InlineData(".m4a", AudioCodecTier.Lossy)]
    [InlineData(".aac", AudioCodecTier.Lossy)]
    [InlineData(".ogg", AudioCodecTier.Lossy)]
    [InlineData(".opus", AudioCodecTier.Lossy)]
    [InlineData(".wma", AudioCodecTier.Lossy)]
    [InlineData(".xyz", AudioCodecTier.Unknown)]
    [InlineData("", AudioCodecTier.Unknown)]
    [InlineData(null, AudioCodecTier.Unknown)]
    public void TierFor_MapsExtensions(string? extension, AudioCodecTier expected)
    {
        Assert.Equal(expected, AudioQuality.TierFor(extension));
    }

    [Fact]
    public void Score_TierDominatesBitrate()
    {
        // A max-bitrate lossy file must never outrank any lossless file.
        Assert.True(AudioQuality.Score(".flac", null) > AudioQuality.Score(".mp3", 320));
        Assert.True(AudioQuality.Score(".flac", 0) > AudioQuality.Score(".mp3", int.MaxValue));
        Assert.True(AudioQuality.Score(".wav", null) > AudioQuality.Score(".opus", int.MaxValue));
        Assert.True(AudioQuality.Score(".flac", 900) > AudioQuality.Score(".wav", 1411));
    }

    [Fact]
    public void Score_BitrateBreaksTiesWithinTier()
    {
        Assert.True(AudioQuality.Score(".mp3", 320) > AudioQuality.Score(".mp3", 128));
        Assert.True(AudioQuality.Score(".flac", 1411) > AudioQuality.Score(".flac", 900));
        Assert.Equal(AudioQuality.Score(".mp3", 192), AudioQuality.Score(".opus", 192));
    }
}
