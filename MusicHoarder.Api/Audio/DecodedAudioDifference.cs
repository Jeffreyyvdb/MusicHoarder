using System.Numerics;

namespace MusicHoarder.Api.Audio;

/// <summary>
/// How much two decodes of one recording differ where they differ most. A fingerprint gives no frames for the
/// end of a track and averages over two seconds, so a cut last word or a very short mute can leave it as it is.
/// </summary>
internal static class DecodedAudioDifference
{
    /// <summary>
    /// The highest share of a 100 ms stretch that may differ. Measured on 30 whole songs at 128 kbps: every MP3 and
    /// 22 Opus encodes stay under it, and one above it only means that file is not used. Taking just the voice out
    /// for 0.3 s goes over it in 95% of the places tried. A mute scores 1, half the volume 0.25.
    /// </summary>
    internal const double Limit = 0.2;

    /// <summary>The start may differ by this much: 150 ms, about the shift <see cref="WholeTrackMatch"/> allows.</summary>
    private static int MaxShift(int sampleRate) => sampleRate * 150 / 1000;

    // A stretch 30 dB under the track's own level is not heard, and encoders differ most there.
    private const double AudibleShare = 0.001;

    /// <summary>
    /// Lines the two up, evens out their volume, and returns the share of the energy that differs in the 100 ms
    /// where that is highest: near 0 for two encodes, 1 where one is silent and more where they play something
    /// else. What one has before or after the other counts too. Null when there is nothing to compare.
    /// Measured with and without the bass: it holds most of the energy, so next to it a voice cut out would hardly
    /// count, and without it nobody would see the bass itself drop out.
    /// </summary>
    public static double? Worst(float[] a, float[] b, int sampleRate)
    {
        // Encoders treat the highest frequencies freely, and those magnify a start a fraction of a sample apart.
        (a, b) = (Average(a, 4), Average(b, 4));
        return WorstOf(a, b, sampleRate) is { } whole
            && WorstOf(WithoutBass(a, sampleRate), WithoutBass(b, sampleRate), sampleRate) is { } withoutBass
            ? Math.Max(whole, withoutBass)
            : null;
    }

    private static double? WorstOf(float[] a, float[] b, int sampleRate)
    {
        var maxShift = MaxShift(sampleRate);
        var window = sampleRate / 10;
        if (Math.Min(a.Length, b.Length) <= 2 * maxShift + window)
            return null;

        var (shift, halfStep) = Align(a, b, maxShift, sampleRate);
        // Index 0 of both is the start of whichever begins first.
        var startA = Math.Max(-shift, 0);
        var startB = Math.Max(shift, 0);
        var length = Math.Max(a.Length + startA, b.Length + startB);
        float A(int i) => At(a, i - startA);
        float B(int i) => halfStep == 0 ? At(b, i - startB) : (At(b, i - startB) + At(b, i - startB + halfStep)) / 2;

        double energyA = 0, energyB = 0, product = 0;
        for (var i = 0; i < length; i++)
        {
            double x = A(i), y = B(i);
            energyA += x * x;
            energyB += y * y;
            product += x * y;
        }
        // A damaged file can decode to samples that are not numbers, and no comparison with those is ever true.
        if (energyA == 0 || energyB == 0 || !double.IsFinite(energyA + energyB + product))
            return null;
        var gain = product / energyB;
        if (gain <= 0)
            return 1;

        var audible = energyA / length * window * AudibleShare;
        var hop = window / 2;
        var worst = 0.0;
        for (var start = 0; ; start += hop)
        {
            // The last stretch ends at the end, so the final milliseconds weigh as much as any other.
            var last = start + window >= length;
            var from = last ? length - window : start;
            double inA = 0, inB = 0, difference = 0;
            for (var i = from; i < from + window; i++)
            {
                double x = A(i), y = B(i) * gain;
                inA += x * x;
                inB += y * y;
                difference += (x - y) * (x - y);
            }
            var loudest = Math.Max(inA, inB);
            if (loudest > audible)
                worst = Math.Max(worst, difference / loudest);
            if (last)
                return worst;
        }
    }

    private static float At(float[] samples, int i) => (uint)i < (uint)samples.Length ? samples[i] : 0;

    /// <summary>Leaves out what lies under about 200 Hz.</summary>
    private static float[] WithoutBass(float[] samples, int sampleRate)
    {
        var bass = Average(samples, sampleRate / 200);
        return [.. samples.Zip(bass, (s, b) => s - b)];
    }

    /// <summary>The average of the <paramref name="count"/> samples around each one, with silence before and after the track.</summary>
    private static float[] Average(float[] samples, int count)
    {
        var average = new float[samples.Length];
        double sum = 0;
        for (var i = -count; i < samples.Length; i++)
        {
            sum += At(samples, i + count / 2) - (double)At(samples, i + count / 2 - count);
            if (i >= 0)
                average[i] = (float)(sum / count);
        }
        return average;
    }

    /// <summary>
    /// The shift at which ten seconds from the middle agree best: <c>a[i + Shift]</c> plays with <c>b[i]</c>, or with
    /// the point halfway to <c>b[i + HalfStep]</c>, as two sources rarely start on the same sample.
    /// </summary>
    private static (int Shift, int HalfStep) Align(float[] a, float[] b, int maxShift, int sampleRate)
    {
        var shortest = Math.Min(a.Length, b.Length);
        var length = Math.Min(10 * sampleRate, shortest - 2 * maxShift - 2);
        var start = (shortest - length) / 2;
        var part = b.AsSpan(start, length);
        var shift = 0;
        var best = float.NegativeInfinity;
        for (var candidate = -maxShift; candidate <= maxShift; candidate++)
        {
            var agreement = Dot(a.AsSpan(start + candidate, length), part);
            if (agreement > best)
                (best, shift) = (agreement, candidate);
        }

        var against = a.AsSpan(start + shift, length);
        var halfStep = 0;
        var bestShare = 0.0;
        foreach (var step in (ReadOnlySpan<int>)[0, 1, -1])
        {
            var between = new float[length];
            for (var i = 0; i < length; i++)
                between[i] = (b[start + i] + b[start + i + step]) / 2;
            var energy = Dot(between, between);
            var share = energy > 0 ? Dot(against, between) / Math.Sqrt(energy) : 0;
            if (share > bestShare)
                (bestShare, halfStep) = (share, step);
        }
        return (shift, halfStep);
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var sum = Vector<float>.Zero;
        var i = 0;
        for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count)
            sum += new Vector<float>(a[i..]) * new Vector<float>(b[i..]);
        var total = Vector.Sum(sum);
        for (; i < a.Length; i++)
            total += a[i] * b[i];
        return total;
    }
}
