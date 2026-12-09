using System.Text;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>What a probe concluded, and (when it found a fixable one) the shift it measured.</summary>
/// <param name="OffsetSeconds">
/// How much later the audio actually is than the LRC claims. Positive means the stored lyrics run early and
/// every line must move later by this much. Applied for <see cref="LyricsSyncStatus.Corrected"/>; reported
/// with <see cref="LyricsSyncStatus.Suspect"/> so the issue can say how far out the lines seemed to be.
/// </param>
/// <param name="Confidence">Fraction of the probed words the transcript agreed with, 0-1.</param>
public record LyricsProbeResult(
    LyricsSyncStatus Status,
    string? Issue,
    double OffsetSeconds,
    double? Confidence,
    bool SpentBudget);

/// <summary>
/// Checks a song's stored LRC against what the audio actually says, using one short Whisper window instead of
/// a whole transcription — and repairs it by shifting every line when, and only when, the evidence that the
/// whole LRC sits at one constant offset is overwhelming. A wrong shift corrupts lyrics that may well have
/// been right; a missed one only costs a whole-song re-sync. Every doubt therefore ends in Suspect, which
/// the re-sync pass handles with a forced alignment of the whole song.
///
/// An Ok is as final as a repair (the song is never probed or re-synced again), so it takes the same kind of
/// proof: the lines themselves heard where the LRC puts them, among them lines the lyric does not repeat.
///
/// <b>1. Confirm.</b> Take the lyric lines the LRC claims fall inside the window and forced-align just those
/// against the window's words. This tests the LRC's own hypothesis directly. Confirmed (Ok) when most of
/// those lines sit within tolerance of their stamps, most of the window's words are that part of the lyric,
/// and the line-by-line fit (see <see cref="LyricsTimingEvidence.Fit"/>) confirms the LRC as it stands, two
/// of the lines heard in place not a refrain: a window of chorus alone fits every place the chorus is sung.
///
/// <b>2. Locate.</b> Otherwise find where the window's words sit in the whole lyric text (Smith-Waterman) and
/// how far that is from where the LRC puts them. Scattered errors mean a different edit (Suspect). Near zero,
/// the LRC is Ok only if the line-by-line fit confirms it outright in a clear, strong match; lines heard out
/// of place make it Suspect, and too little evidence either way Unverifiable. A tight cluster elsewhere is a
/// candidate offset — only a candidate, because this is the ambiguous question: a chorus sung three times
/// matches three places, and a thin transcript that caught only the chorus can make a correct LRC look a
/// minute out.
///
/// <b>3. Prove the shift.</b> A candidate becomes Corrected only if all of these hold, else the song is Suspect:
/// <list type="bullet">
/// <item>enough of the window matched (<see cref="LyricsTimingOptions.MinCorrectionConfidence"/>) and no
/// other stretch of the lyric matched nearly as well at another offset;</item>
/// <item>the shifted lines, as they would be saved, stay inside the track, with no slack;</item>
/// <item>in the first window AND in a second, separate one (as far from the first as a window with enough
/// verse lines to judge can be), the shifted timing is positively confirmed and the original timing
/// positively rejected, each judged line by line where that timing puts the line. A line missing from a thin
/// transcript counts for neither; only words sung inside a line's own slot can contradict it; and lines the
/// lyric repeats cannot carry the confirmation on their own.</item>
/// </list>
///
/// The probe never rewrites words. Anything it changes is a timestamp, which is why a song it repairs is
/// still the human lyric and is labelled <see cref="LyricsProvenance.AiEnhanced"/> rather than AI-generated.
/// </summary>
public sealed class LyricsTimingProbe(
    ILyricsTranscriptionService transcriber,
    TranscriptionAudioBudget budget,
    IOptionsMonitor<LyricsTimingOptions> options,
    ILogger<LyricsTimingProbe> logger)
{
    /// <summary>
    /// Recorded on every shift this probe makes (<see cref="SongMetadata.LyricsSyncShiftProbeVersion"/>). Raise it
    /// whenever a change to how the probe decides on a shift means the shifts made before need looking at again:
    /// <see cref="LyricsProbeShiftRepair"/> takes back the shifts of every version before
    /// <see cref="LyricsProbeShiftRepair.FirstSoundProbeVersion"/>. Version 2 is the first that proves a shift
    /// line by line in two windows; version 1 shifted on a single whole-lyric match.
    /// </summary>
    public const int ShiftVersion = 2;

    /// <summary>The most audio one probe can spend: a second window is only ever listened to after the first.</summary>
    public static int MaxWindowsPerProbe => 2;

    /// <summary>True when the probe is switched on and transcription is configured.</summary>
    public bool IsAvailable => options.CurrentValue.EnableAiProbe && transcriber.IsConfigured;

    /// <summary>True when the probe is switched on and transcription is configured + runtime-enabled.</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        options.CurrentValue.EnableAiProbe && await transcriber.IsAvailableAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Probes one song and returns the verdict. Does NOT write to <paramref name="song"/> — the caller decides
    /// whether to persist, because the sweep and the on-demand endpoint report differently. Returns null when
    /// the probe is switched off or unconfigured. Throws <see cref="TranscriptionRateLimitedException"/> when it
    /// could not listen to the first window (no budget, or the provider refused): that is "we did not look",
    /// never a verdict, because recording one would spend a bounded probe attempt on our own throttling. Once
    /// the first window is paid for the probe always returns a verdict, so the caller records the attempt.
    /// </summary>
    public async Task<LyricsProbeResult?> ProbeAsync(
        SongMetadata song, string audioFilePath, TranscriptionPurpose purpose, CancellationToken ct = default)
    {
        var opts = options.CurrentValue;
        if (!await IsAvailableAsync(ct).ConfigureAwait(false))
            return null;

        var sung = LyricsTimingEvidence.SungLines(LyricsTimingValidator.ParseLrc(song.SyncedLyrics));
        if (sung.Count < 4)
            return new LyricsProbeResult(LyricsSyncStatus.Unverifiable, "too few timed lines to probe", 0, null, false);

        if (!File.Exists(audioFilePath))
            return new LyricsProbeResult(LyricsSyncStatus.Unverifiable, "audio file not found on disk", 0, null, false);

        // A song of unknown length can still be confirmed, but never shifted: there is no end to check a
        // shift against and no honest place for a second window.
        var duration = KnownLength(song);
        var window = opts.ProbeWindowSeconds;
        var placedIn = duration ?? sung[^1].Start + 30;
        var first = WindowAt(placedIn * opts.ProbeWindowPosition, placedIn, window);

        IReadOnlyList<TimedWord> words;
        try
        {
            words = await ListenAsync(song, audioFilePath, purpose, first.Start, window, ct);
        }
        catch (TranscriptionUnavailableException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or TranscriptionRateLimitedException))
        {
            logger.LogWarning(ex, "Lyrics timing probe failed for SongId={SongId}.", song.Id);
            return new LyricsProbeResult(LyricsSyncStatus.Unverifiable, "the timing probe could not be completed", 0, null, true);
        }

        if (words.Count == 0)
        {
            // A window of pure instrumental. Says nothing either way, and re-rolling it costs budget, so let
            // the caller record the attempt and move on.
            return new LyricsProbeResult(
                LyricsSyncStatus.Unverifiable, "no words were sung in the probed window", 0, null, true);
        }

        // --- Step 1: does the LRC's own claim hold up here? ---
        // The alignment pairs the claimed lines with the window's words, and most of the window must be those
        // words. It is held to the same line-by-line bar as any other Ok: lines heard in place, two of them
        // lines the lyric does not repeat (a window of chorus alone fits every place the chorus is sung),
        // agreeing with each other, and far outnumbering any line the words speak against.
        var asStamped = LyricsTimingEvidence.Fit(sung, words, first.Start, first.End, 0, opts);
        if (LyricsTimingEvidence.ConfirmByAlignment(sung, words, first.Start, first.End, opts) is { } confirmed
            && asStamped.Confirms(opts))
        {
            logger.LogDebug(
                "Lyrics timing probe for SongId={SongId}: LRC confirmed (median error {Error:F2}s).",
                song.Id, confirmed.Error);
            return new LyricsProbeResult(LyricsSyncStatus.Ok, null, confirmed.Error, confirmed.MatchRatio, true);
        }

        // --- Step 2: where do these words really belong? ---
        var located = LyricsTimingEvidence.Locate(sung, words, opts);
        if (located is not { } at)
        {
            return new LyricsProbeResult(
                LyricsSyncStatus.Unverifiable,
                "the probed window could not be matched to the lyrics",
                0,
                null,
                true);
        }

        if (at.Spread > opts.ConstantOffsetSpreadSeconds)
        {
            return Suspect(
                $"the timing drifts rather than sitting {FormatSeconds(at.Offset)} out throughout, so the lyrics were written for a different edit of the track",
                at);
        }

        if (Math.Abs(at.Offset) <= opts.OkToleranceSeconds)
        {
            // The words sit where the LRC puts them on average, but the alignment above did not confirm it.
            // An Ok is permanent (the song is never probed or re-synced again), so it takes the same proof as
            // a shift: the lines themselves, heard in place, in a match that is clear and strong.
            if (asStamped.Confirms(opts) && !at.Ambiguous && at.Confidence >= opts.MinCorrectionConfidence)
                return new LyricsProbeResult(LyricsSyncStatus.Ok, null, at.Offset, at.Confidence, true);
            if (asStamped.Objects)
                return Suspect("some lines sit seconds away from where the lyrics put them", at);

            // Nothing against the timing either: the window was thinly heard, or held only lines the lyric
            // repeats. Unverifiable leaves the human LRC as it is and spends nothing more on it.
            return new LyricsProbeResult(
                LyricsSyncStatus.Unverifiable, "the probed window could not confirm the timing line by line", at.Offset, at.Confidence, true);
        }

        // --- Step 3: a candidate offset. Shift only on overwhelming evidence. ---
        var offset = at.Offset;
        var outOfPlace = $"the lyrics sit about {FormatSeconds(offset)} {(offset > 0 ? "early" : "late")} in part of the track";

        if (at.Confidence < opts.MinCorrectionConfidence || at.Ambiguous || duration is not double length
            || !StaysInsideTrack(song.SyncedLyrics, offset, length)
            || !ShiftProven(sung, words, first, offset, opts))
        {
            return Suspect(outOfPlace, at);
        }

        var second = SecondWindow(sung, first, length, offset);
        if (second is null)
            return Suspect(outOfPlace, at);

        IReadOnlyList<TimedWord> secondWords;
        try
        {
            secondWords = await ListenAsync(song, audioFilePath, purpose, second.Value.Start, window, ct);
        }
        catch (Exception ex)
        {
            // The first window is paid for and already showed the timing wrong, so this is still a verdict —
            // throwing would leave that spend unrecorded and the song first in line to be paid for again. That
            // holds for a shutdown too: the caller saves this verdict before it stops.
            logger.LogInformation(
                "Lyrics timing probe for SongId={SongId}: could not listen to a second window ({Reason}); leaving the {Offset:F1}s offset unconfirmed.",
                song.Id, ex.Message, offset);
            return Suspect(outOfPlace, at);
        }

        if (!ShiftProven(sung, secondWords, second.Value, offset, opts))
            return Suspect(outOfPlace, at);

        logger.LogInformation(
            "Lyrics timing probe for SongId={SongId}: constant {Offset:F1}s offset over {Matched} words (spread {Spread:F2}s), proven in two windows — repairing by shifting.",
            song.Id, offset, at.Matched, at.Spread);
        return new LyricsProbeResult(LyricsSyncStatus.Corrected, null, offset, at.Confidence, true);
    }

    private readonly record struct Window(double Start, double End);

    /// <summary>
    /// The track's length in seconds, or null when unknown. With both fields set the shorter wins: whole
    /// seconds may be rounded up, and a shift is checked against the end, so the length must never be overstated.
    /// </summary>
    private static double? KnownLength(SongMetadata song)
    {
        double? seconds = song.DurationSeconds is > 0 ? song.DurationSeconds.Value : null;
        double? exact = song.DurationMs is > 0 ? song.DurationMs.Value / 1000.0 : null;
        return seconds is double s && exact is double ms ? Math.Min(s, ms) : seconds ?? exact;
    }

    /// <summary>
    /// Whether every sung line of the LRC, shifted and written out as it would be saved (to the centisecond,
    /// which can round up), still lies inside the track, with no slack either side. Blank timestamp lines
    /// (a screen clear at 0:00, an end marker) carry no words and are left out.
    /// </summary>
    private static bool StaysInsideTrack(string? lrc, double offset, double length)
    {
        // The shift clamps a line it would move before zero, so the start is checked on the lines as stamped.
        var stamped = LyricsTimingEvidence.SungLines(LyricsTimingValidator.ParseLrc(lrc));
        var shifted = LyricsTimingEvidence.SungLines(LyricsTimingValidator.ParseLrc(LyricsTimingValidator.ShiftLrc(lrc, offset)));
        return stamped.Count > 0 && stamped.Min(l => l.Start) + offset >= 0
            && shifted.Count > 0 && shifted.All(l => l.Start <= length);
    }

    /// <summary>A window of <paramref name="length"/> seconds opening near <paramref name="at"/>, kept wholly inside the track — a window that runs off the end is paid-for silence.</summary>
    private static Window WindowAt(double at, double duration, double length)
    {
        var start = Math.Clamp(at, 0, Math.Max(0, duration - length));
        return new Window(start, start + length);
    }

    /// <summary>In this window, is the shifted timing positively confirmed AND the original positively rejected?</summary>
    private static bool ShiftProven(
        IReadOnlyList<LrcLine> sung, IReadOnlyList<TimedWord> words, Window window, double offset, LyricsTimingOptions opts)
        => LyricsTimingEvidence.Fit(sung, words, window.Start, window.End, offset, opts).Confirms(opts)
           && LyricsTimingEvidence.Fit(sung, words, window.Start, window.End, 0, opts).Rejects();

    /// <summary>
    /// A second window that does not overlap the first: one where both timings put enough lines to judge, and
    /// of those the furthest from the first. Distance is what makes it a second witness: a tempo a few percent
    /// off looks like a constant offset across any thirty seconds, and only shows as the error grows. Density
    /// counts up to <see cref="EnoughLinesToJudge"/>, so a busier window next door never beats a sufficient one
    /// far away. A window where the shift puts fewer than two lines the lyric does not repeat (a stretch of
    /// chorus) can never confirm it, so it is passed over. Null when no window holds at least three judgeable
    /// lines under both timings, and then nothing is spent on one.
    /// </summary>
    private static Window? SecondWindow(IReadOnlyList<LrcLine> sung, Window first, double duration, double offset)
    {
        var length = first.End - first.Start;
        var repeated = LyricsTimingEvidence.RepeatedLines(sung);
        Window? best = null;
        var bestLines = 2;
        var bestDistance = -1.0;
        for (var at = 0.0; at + length <= duration; at += 5)
        {
            var w = new Window(at, at + length);
            if (w.Start < first.End && first.Start < w.End)
                continue;
            if (LyricsTimingEvidence.DistinctLines(sung, repeated, w.Start, w.End, offset) < 2)
                continue;
            var lines = Math.Min(
                EnoughLinesToJudge,
                Math.Min(
                    LyricsTimingEvidence.JudgeableLines(sung, w.Start, w.End, offset),
                    LyricsTimingEvidence.JudgeableLines(sung, w.Start, w.End, 0)));
            var distance = Math.Abs(w.Start - first.Start);
            if (lines > bestLines || (lines == bestLines && best is not null && distance > bestDistance))
            {
                best = w;
                bestLines = lines;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>Judgeable lines beyond which a second window is no better a witness for holding more.</summary>
    private const int EnoughLinesToJudge = 6;

    /// <summary>Transcribes one window through the audio budget.</summary>
    private Task<IReadOnlyList<TimedWord>> ListenAsync(
        SongMetadata song, string audioFilePath, TranscriptionPurpose purpose, double start, double length, CancellationToken ct)
        // Prime Whisper with the words we expect to hear anywhere in the song. It cannot tell us WHERE
        // they are — that is the whole question — but it markedly improves which ones it gets right.
        => budget.SpendAsync(
            purpose,
            length,
            retry => transcriber.TranscribeClipAsync(audioFilePath, start, length, BuildPrompt(song), ct, retry),
            ct);

    private static LyricsProbeResult Suspect(string issue, Location at)
        => new(LyricsSyncStatus.Suspect, issue, at.Offset, at.Confidence, true);

    /// <summary>The song's own words, for Whisper's prompt. Plain lyrics if we have them, else the LRC's text.</summary>
    private static string? BuildPrompt(SongMetadata song)
    {
        var text = song.PlainLyrics;
        if (string.IsNullOrWhiteSpace(text))
        {
            var sb = new StringBuilder();
            foreach (var line in LyricsTimingValidator.ParseLrc(song.SyncedLyrics))
                sb.Append(line.Text).Append(' ');
            text = sb.ToString();
        }

        if (string.IsNullOrWhiteSpace(text))
            return null;

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Take(150));
    }

    private static string FormatSeconds(double seconds)
    {
        var total = Math.Abs(seconds);
        return total < 60 ? $"{total:F0}s" : $"{(int)total / 60}m{(int)total % 60:00}s";
    }
}
