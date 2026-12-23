using MusicHoarder.Api.Audio;

namespace MusicHoarder.Api.Tests.Audio;

public class DecodedAudioDifferenceTests
{
    private const int Rate = 22_050;

    /// <summary>Twelve seconds of tones that change every quarter second, so a wrong alignment shows.</summary>
    private static float[] Track()
    {
        var random = new Random(7);
        var samples = new float[Rate * 12];
        double phase = 0, step = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            if (i % (Rate / 4) == 0)
                step = 2 * Math.PI * random.Next(150, 2_000) / Rate;
            samples[i] = (float)(0.3 * Math.Sin(phase += step));
        }
        return samples;
    }

    private static float[] Changed(double atSeconds, double seconds, Func<float, float> change)
    {
        var samples = Track();
        var from = (int)(atSeconds * Rate);
        for (var i = from; i < Math.Min(from + (int)(seconds * Rate), samples.Length); i++)
            samples[i] = change(samples[i]);
        return samples;
    }

    /// <summary>What a lossy encoder leaves: noise about 20 dB under the music.</summary>
    private static float[] Encoded(float[] samples)
    {
        var random = new Random(3);
        return [.. samples.Select(s => s + (float)(random.NextDouble() - 0.5) * 0.07f)];
    }

    public static TheoryData<string, float[], bool> Pairs() => new()
    {
        { "an encode", Encoded(Track()), true },
        { "quieter as a whole", [.. Encoded(Track()).Select(s => s * 0.4f)], true },
        { "50 ms of silence first", [.. new float[Rate / 20], .. Encoded(Track())], true },
        { "50 ms cut from the start", Encoded(Track()[(Rate / 20)..]), false },
        { "half a sample later", [.. Track().Zip(Track().Skip(1), (a, b) => (a + b) / 2)], true },
        { "rumble nobody hears left out", Encoded([.. Track().Select((s, i) => s + Rumble(i))]), true },
        { "0.1 s muted", Encoded(Changed(5.03, 0.1, _ => 0)), false },
        { "0.3 s at half the volume", Encoded(Changed(5.03, 0.3, s => s / 2)), false },
        { "0.3 s of something else", Encoded(Changed(5.03, 0.3, s => -s)), false },
        { "the last 0.15 s muted", Encoded(Changed(11.85, 1, _ => 0)), false },
        { "the last 0.15 s cut off", Encoded(Track()[..(int)(11.85 * Rate)]), false },
        { "0.4% faster", [.. Enumerable.Range(0, (int)(Track().Length / 1.004) - 1).Select(i => Track0[(int)(i * 1.004)])], false },
        { "upside down", [.. Track().Select(s => -s)], false },
    };

    /// <summary>10 Hz, louder than the music.</summary>
    private static float Rumble(int i) => (float)(0.5 * Math.Sin(2 * Math.PI * 10 * i / Rate));

    private static readonly float[] Track0 = Track();

    [Theory]
    [MemberData(nameof(Pairs), DisableDiscoveryEnumeration = true)]
    public void Only_another_encode_of_the_same_audio_stays_under_the_limit(string name, float[] other, bool same)
    {
        var worst = DecodedAudioDifference.Worst(Track(), other, Rate);
        var reversed = DecodedAudioDifference.Worst(other, Track(), Rate);
        Assert.True(worst <= DecodedAudioDifference.Limit == same, $"{name}: {worst}");
        Assert.True(reversed <= DecodedAudioDifference.Limit == same, $"{name}, the other way round: {reversed}");
    }

    [Theory]
    [InlineData(1, 0.6, true)]
    [InlineData(1, 1.6, false)]
    [InlineData(0.45, 0, false)]
    [InlineData(0, 0, false)]
    public void A_quiet_passage_may_lose_detail_but_not_its_sound(double volume, double detail, bool same)
    {
        // Two tones close together, so that both keep the same share of their energy in the comparison.
        double music = 0, other = 0;
        float[] WithQuietPassage(double volume, double detail) => Changed(5, 0.5, _ => (float)(0.018
            * (volume * Math.Sin(music += 2 * Math.PI * 600 / Rate) + detail * Math.Sin(other += 2 * Math.PI * 700 / Rate))));
        var original = WithQuietPassage(1, 0);
        music = 0;

        var worst = DecodedAudioDifference.Worst(original, WithQuietPassage(volume, detail), Rate);

        Assert.True(worst <= DecodedAudioDifference.Limit == same, $"{worst}");
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_sample_that_is_not_a_number_says_nothing(float sample)
        => Assert.Null(DecodedAudioDifference.Worst(Track(), Changed(5, 0.001, _ => sample), Rate));

    [Fact]
    public void Silence_and_a_track_too_short_to_line_up_say_nothing()
    {
        Assert.Null(DecodedAudioDifference.Worst(new float[Rate * 5], new float[Rate * 5], Rate));
        Assert.Null(DecodedAudioDifference.Worst(Track()[..2_000], Track()[..2_000], Rate));
    }
}
