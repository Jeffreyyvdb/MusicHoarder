using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Options;

/// <summary>
/// Configuration for lyrics timing validation — deciding whether a stored LRC's timestamps actually belong
/// to the audio we hold, and shifting them when the evidence that they merely sit at one offset is overwhelming.
///
/// The free arithmetic checks (<c>LyricsTimingValidator</c>) always run and are not configurable. What this
/// section governs is the paid half: a short Whisper window per suspect song, and the budget that keeps it
/// inside a free-tier plan. The defaults are sized for Groq's free tier from 2026-12-14, which meters
/// <b>audio-seconds</b> (1,800/hour, 7,200/day) and <b>requests</b> (10/minute, 100/day) per model, and each
/// background ceiling leaves a share of its limit for transcriptions someone asks for by hand. The probe
/// listens to 30 seconds of a song rather than all of it to spare the audio, but costs a request all the same.
/// </summary>
public class LyricsTimingOptions
{
    public const string SectionName = "LyricsTiming";

    /// <summary>Master switch for the paid probe. The free checks run regardless.</summary>
    public bool EnableAiProbe { get; set; } = true;

    /// <summary>
    /// Whether the background sweep may spend probe budget on its own. Off means only the per-song endpoint
    /// (the "verify timing" button) can spend it.
    /// </summary>
    public bool EnableProbeSweep { get; set; } = true;

    /// <summary>How much audio each probe listens to. Longer is more reliable and costs proportionally more.</summary>
    [Range(10, 120)]
    public double ProbeWindowSeconds { get; set; } = 30;

    /// <summary>
    /// Where in the track the window opens, as a fraction of its length. Mid-song is the safest bet for
    /// finding sung words: intros and outros are where the instrumental stretches live.
    /// </summary>
    [Range(0.05, 0.9)]
    public double ProbeWindowPosition { get; set; } = 0.45;

    /// <summary>
    /// The background sweeps stop once total transcription spend in the rolling hour reaches this, manual runs
    /// included. Groq's free whisper tier allows 1,800, so the default keeps 600 seconds (two or three whole
    /// songs) an hour for the AI lyrics button.
    /// </summary>
    [Range(0, 1_000_000)]
    public int AudioSecondsPerHour { get; set; } = 1200;

    /// <summary>
    /// The same ceiling over the rolling day. Groq's free whisper tier allows 7,200, so the default keeps
    /// 1,800 seconds (about eight whole songs) a day for transcriptions someone asks for by hand.
    /// </summary>
    [Range(0, 10_000_000)]
    public int AudioSecondsPerDay { get; set; } = 5400;

    /// <summary>
    /// The same ceiling over requests in the rolling day, counted over the same rows as the audio, manual runs
    /// and retries included. Every probe is a request however short its audio, so on Groq's free tier (100 a
    /// day) this binds before the audio does. The default keeps 25 a day for manual runs.
    /// </summary>
    [Range(0, 1_000_000)]
    public int RequestsPerDay { get; set; } = 75;

    public int BackgroundAudioCeilingSeconds => Math.Min(AudioSecondsPerHour, AudioSecondsPerDay);

    /// <summary>Songs the sweep probes per pass, so one pass can never drain the whole hour's budget at once.</summary>
    [Range(1, 500)]
    public int SweepBatchSize { get; set; } = 20;

    /// <summary>Pause between sweep passes when there was nothing to do.</summary>
    [Range(10, 86400)]
    public int SweepIdleSeconds { get; set; } = 300;

    /// <summary>
    /// How far a line may sit from where the audio says it is and still count as correct. Karaoke tolerance:
    /// a listener notices about a second, and Whisper's own word boundaries are not sharper than that.
    /// </summary>
    [Range(0.2, 10.0)]
    public double OkToleranceSeconds { get; set; } = 1.5;

    /// <summary>
    /// How tightly the per-word and per-line errors must agree before the probe treats them as one constant
    /// offset. Errors that scatter more widely than this mean the LRC does not merely start late, it runs at a
    /// different pace (a sped-up or extended edit), and shifting it would not fix it.
    /// </summary>
    [Range(0.2, 10.0)]
    public double ConstantOffsetSpreadSeconds { get; set; } = 2.0;

    /// <summary>Below this many matched words the window said nothing useful and no verdict is recorded.</summary>
    [Range(3, 100)]
    public int MinMatchedWords { get; set; } = 8;

    /// <summary>
    /// The least share of the first window's heard words that must match the lyrics before a measured offset
    /// is even considered for a shift. Below it the lyrics may belong to a different recording, and some
    /// words lining up by chance is not enough to rewrite every timestamp on.
    /// </summary>
    [Range(0.0, 1.0)]
    public double MinCorrectionConfidence { get; set; } = 0.5;

    /// <summary>Give up probing a song after this many attempts, so an unfixable row stops costing budget.</summary>
    [Range(1, 10)]
    public int MaxProbeAttempts { get; set; } = 2;

    /// <summary>
    /// Whether the sweep also probes songs the free checks passed but no probe has listened to yet. The free
    /// checks only catch gross mistakes (an LRC timed for a different-length recording, lines past the end), so
    /// a sloppily timed or uniformly shifted LRC passes them and would otherwise never be looked at. These
    /// come after every Suspect song, newest first, and draw on the same audio budget.
    /// </summary>
    public bool ProbeUnconfirmedSongs { get; set; } = true;

    /// <summary>
    /// Whether the sweep re-syncs a song by itself once a probe has found its timing wrong in a way it would
    /// not shift (drifting, or an offset it could not prove). It runs the same full transcription and forced alignment as the "Sync with AI"
    /// button, which keeps the song's official words and only re-times them, and makes that the version the
    /// player shows. Off means those songs wait for the button.
    /// </summary>
    public bool EnableAutoResync { get; set; } = true;

    /// <summary>
    /// Most automatic re-syncs per rolling day. Each one transcribes the whole song, so it costs a song's
    /// length in audio-seconds from the same budget as the probes (about 200s, against 30s for a probe); the
    /// cap keeps re-syncs from crowding the probes out. <c>0</c> turns automatic re-syncs off.
    /// </summary>
    [Range(0, 1000)]
    public int AutoResyncPerDay { get; set; } = 5;

    /// <summary>
    /// Most audio the probe pass sends in a rolling day. The probes and the AI sync pass share the background
    /// ceiling, and a probe sweep through an unprobed back catalogue would otherwise take all of it, leaving
    /// songs with no LRC at all waiting behind songs whose LRC is most likely fine. The default is thirty
    /// thirty-second windows; whatever the probes leave goes to AI sync. A song is only started while the share
    /// still covers two windows (a probe may need a second one to prove a shift), so a share below twice
    /// <see cref="ProbeWindowSeconds"/> runs no probes at all.
    /// </summary>
    [Range(0, 10_000_000)]
    public int ProbeAudioSecondsPerDay { get; set; } = 900;

    /// <summary>
    /// Whether the sweep gives AI-timed lyrics to songs that have no LRC: a full transcription, forced-aligned
    /// to the song's official words when it has them, the AI's own words when it does not. It runs again when
    /// a lyrics re-check later brings official words, so an AI guess becomes the real lyrics re-timed. Works
    /// from both ends of the library, newest and oldest additions alternately, so new songs are not stuck
    /// behind the back catalogue and the back catalogue is not starved by new songs.
    ///
    /// Unset by default, which means off and lets the web app ask the admin; the answer, stored in
    /// <see cref="Persistence.RuntimeSettings.LyricsAutoSyncEnabled"/>, overrides this. Off unless chosen
    /// because it sends the whole unsynced library to the transcription provider, which bills per minute
    /// unless it is a free tier.
    /// </summary>
    public bool? EnableAutoSync { get; set; }
}
