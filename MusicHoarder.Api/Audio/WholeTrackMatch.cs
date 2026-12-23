using System.Numerics;

namespace MusicHoarder.Api.Audio;

/// <summary>
/// How well two whole-track Chromaprint fingerprints agree. <see cref="ChromaprintComparer.Similarity(uint[], uint[], int)"/>
/// averages over the track, so a word muted in one of them hardly moves it; this also keeps the worst
/// two seconds, allows almost no shift, and counts the frames one track has more than the other.
/// </summary>
/// <param name="Similarity">Agreement over the whole track, 0 to 1.</param>
/// <param name="WorstStretch">Agreement over the <see cref="StretchFrames"/> frames that agree least, 0 to 1.</param>
/// <param name="ExtraFrames">The difference in length, in fingerprint frames.</param>
/// <param name="WorstMoment"><see cref="DecodedAudioDifference.Worst"/>. Null when the fingerprints already ruled the pair out.</param>
public readonly record struct WholeTrackMatch(double Similarity, double WorstStretch, int ExtraFrames, double? WorstMoment = null)
{
    /// <summary>About two seconds: a frame is 0.124 s. A longer stretch hides a short muted word.</summary>
    internal const int StretchFrames = 16;

    // Lyrics and music videos stay timed to the song, so the audio may start at most one frame earlier or later.
    private const int MaxShift = 1;
    private const int MaxExtraFrames = 8;

    // Measured on 24 tracks. Encodes of one recording at 128 kbps or more score at least 0.985 overall and
    // 0.953 in their worst stretch. With 0.4 s muted the worst stretch is at most 0.938, and a tempo change
    // of 1%, a pitch change of 2% or a start half a second later scores below 0.90 overall.
    private const double MinSimilarity = 0.98;
    private const double MinWorstStretch = 0.95;

    /// <summary>Whether the two are the same recording, start to end, in different encodings.</summary>
    public bool IsSameAudio => FingerprintsAgree && WorstMoment <= DecodedAudioDifference.Limit;

    /// <summary>Whether the fingerprints alone say so. They cannot see the last moments of a track or a very short mute.</summary>
    public bool FingerprintsAgree =>
        Similarity >= MinSimilarity && WorstStretch >= MinWorstStretch && ExtraFrames <= MaxExtraFrames;

    /// <summary>Compares two compressed fingerprints. Null when either cannot be decoded.</summary>
    public static WholeTrackMatch? Between(string? a, string? b) =>
        ChromaprintComparer.TryDecode(a, out var framesA) && ChromaprintComparer.TryDecode(b, out var framesB)
            ? Between(framesA, framesB)
            : null;

    internal static WholeTrackMatch Between(uint[] a, uint[] b)
    {
        var best = new WholeTrackMatch(0, 0, Math.Abs(a.Length - b.Length));
        for (var shift = -MaxShift; shift <= MaxShift; shift++)
        {
            var startA = Math.Max(shift, 0);
            var startB = Math.Max(-shift, 0);
            var length = Math.Min(a.Length - startA, b.Length - startB);
            if (length < StretchFrames)
                continue;

            long errors = 0;
            var stretch = 0;
            var worst = 0;
            for (var i = 0; i < length; i++)
            {
                var wrong = BitOperations.PopCount(a[startA + i] ^ b[startB + i]);
                errors += wrong;
                stretch += wrong;
                if (i >= StretchFrames)
                    stretch -= BitOperations.PopCount(a[startA + i - StretchFrames] ^ b[startB + i - StretchFrames]);
                worst = Math.Max(worst, stretch);
            }
            var similarity = 1 - errors / (32.0 * length);
            if (similarity > best.Similarity)
                best = best with { Similarity = similarity, WorstStretch = 1 - worst / (32.0 * StretchFrames) };
        }
        return best;
    }
}
