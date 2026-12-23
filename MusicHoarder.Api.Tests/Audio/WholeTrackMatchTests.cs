using MusicHoarder.Api.Audio;

namespace MusicHoarder.Api.Tests.Audio;

public class WholeTrackMatchTests
{
    /// <summary>Four minutes of random frames.</summary>
    private static readonly uint[] Track = Frames(seed: 1, 1_938);

    [Fact]
    public void Another_encoding_of_the_same_recording_is_the_same_audio()
        => Assert.True(WholeTrackMatch.Between(Track, Noisy(Track, flips: 700)).FingerprintsAgree);

    [Fact]
    public void A_muted_word_is_not_the_same_audio_although_the_average_hardly_moves()
    {
        var muted = Track.ToArray();
        for (var i = 900; i < 910; i++)
            muted[i] ^= 0x00F0_F000;

        var match = WholeTrackMatch.Between(Track, muted);

        Assert.True(match.Similarity > 0.99);
        Assert.False(match.FingerprintsAgree);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(4, false)]
    public void Audio_that_starts_later_would_put_the_lyrics_out_of_time(int frames, bool same)
        => Assert.Equal(same, WholeTrackMatch.Between(Track, Track[frames..]).FingerprintsAgree);

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void A_longer_ending_is_another_version(int frames, bool same)
        => Assert.Equal(same, WholeTrackMatch.Between(Track, [.. Track, .. Frames(seed: 2, frames)]).FingerprintsAgree);

    [Fact]
    public void Another_recording_is_not_the_same_audio()
        => Assert.False(WholeTrackMatch.Between(Track, Frames(seed: 3, Track.Length)).FingerprintsAgree);

    [Fact]
    public void Too_little_audio_proves_nothing()
        => Assert.False(WholeTrackMatch.Between(Track[..10], Track[..10]).FingerprintsAgree);

    [Fact]
    public void An_unreadable_fingerprint_gives_no_answer()
        => Assert.Null(WholeTrackMatch.Between("not a fingerprint", null));

    private static uint[] Frames(int seed, int count)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ => (uint)random.NextInt64(uint.MaxValue))];
    }

    private static uint[] Noisy(uint[] frames, int flips)
    {
        var random = new Random(9);
        var noisy = frames.ToArray();
        for (var i = 0; i < flips; i++)
            noisy[i * frames.Length / flips] ^= 1u << random.Next(32);
        return noisy;
    }
}
