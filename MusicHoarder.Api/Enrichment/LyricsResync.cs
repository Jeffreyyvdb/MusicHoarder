using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>What storing a transcription on a song changed, beyond the transcription itself.</summary>
/// <param name="Promoted">The transcription became the song's displayed (and tagged) lyrics.</param>
/// <param name="RetagQueued">The built file was queued to be re-tagged with the new lyrics.</param>
public readonly record struct TranscriptionApplied(bool Promoted, bool RetagQueued);

/// <summary>
/// Stores a finished transcription on a song and decides whether it becomes what the player shows. Shared by
/// the "Sync with AI" button and the timing sweep's automatic re-sync, so the two can never disagree about
/// when an AI version replaces the LRCLIB one.
/// </summary>
public static class LyricsResync
{
    /// <param name="wordsStampUtc">
    /// The song's <see cref="SongMetadata.LyricsTextChangedAtUtc"/> when the transcription started: which
    /// version of the official words it was aligned to. A lyrics re-check can bring new words while the audio
    /// is out, and a result made for the old ones must neither replace nor be shown over the new.
    /// </param>
    public static TranscriptionApplied Apply(SongMetadata song, TranscriptionResult result, DateTime? wordsStampUtc)
    {
        var wordsUnchanged = song.LyricsTextChangedAtUtc == wordsStampUtc;

        // The transcriber looks the words up on LRCLIB itself when the song holds none. Words it found and
        // aligned to are the song's official lyrics now; without this the next lyrics re-check would bring
        // the same words as new and the AI sync pass would transcribe the song again to align them.
        if (wordsUnchanged && result.AlignedToReference && string.IsNullOrWhiteSpace(song.PlainLyrics)
            && song.TryApplyLyricsUpgrade(null, result.PlainLyrics, instrumental: false, lrclibId: result.ReferenceLrclibId))
        {
            // That was an LRCLIB lookup, and History dates the words it found by it.
            song.LyricsLastAttemptedAtUtc = DateTime.UtcNow;
            wordsStampUtc = song.LyricsTextChangedAtUtc;
        }

        var wasAligned = song.TranscriptionAlignedToReference;
        var timesTheseWords = result.AlignedToReference && song.LyricsTextChangedAtUtc == wordsStampUtc;
        var hasOfficialLrc = !string.IsNullOrWhiteSpace(song.SyncedLyrics);
        // An LRC the timer could not read counts as heard too little, so a stored timing still marks the song as
        // timed and the backfill (LyricsTimingQueries.WhereDueForAutoResync) does not take it again.
        var timing = result.LineTiming
            ?? (timesTheseWords && hasOfficialLrc ? new LyricsLineTiming(LineTimingVerdict.Insufficient, []) : null);
        var verdict = timesTheseWords && hasOfficialLrc ? timing?.Verdict : null;

        // A retimed song keeps its heard lines at their heard times for players and files too; the other lines
        // keep the aligner's estimate. The app's viewer shows only the heard times (StoredLineTiming.PartialLrcFor).
        var synced = verdict == LineTimingVerdict.Retimed
            ? LyricsLineTimer.FormatWithFallback(timing!.Lines, LyricsTimingValidator.ParseLrc(result.SyncedLyrics))
            : result.SyncedLyrics;
        // Stored separately from SyncedLyrics/PlainLyrics so it never clobbers the LRCLIB version.
        song.ApplyTranscriptionResult(
            synced, result.PlainLyrics, result.Model, result.AlignedToReference,
            StoredLineTiming.ToJson(timing, result.Model));
        song.TranscriptionWordsStampUtc = wordsStampUtc;

        // The LRC was heard where it stands: the audio confirms it, as a probe would have. A probe's shift
        // keeps its own verdict.
        if (verdict == LineTimingVerdict.Confirmed && song.LyricsSyncStatus != LyricsSyncStatus.Corrected)
        {
            song.RecordLyricsSyncProbeAttempt();
            song.ApplyLyricsSyncVerdict(LyricsSyncStatus.Ok, null);
        }

        // A re-sync of the song's OWN official words (forced alignment against the LRCLIB text) is the same
        // words with better timing, so it becomes the default automatically, unless the line timer heard the
        // LRC already in place: then the LRC is as good and stays. A transcription with no reference text is the
        // AI's guess at the words and is never promoted; the user picks that one from the compare view.
        var showAi = timesTheseWords
            && !string.IsNullOrWhiteSpace(song.TranscribedSyncedLyrics)
            && verdict != LineTimingVerdict.Confirmed;
        var promoted = false;
        var demoted = false;
        if (showAi && song.PreferredLyricsSource != PreferredLyricsSource.Transcribed)
        {
            song.PreferredLyricsSource = PreferredLyricsSource.Transcribed;
            promoted = true;
        }
        else if (!showAi && (wasAligned || timesTheseWords)
            && song.PreferredLyricsSource == PreferredLyricsSource.Transcribed
            && (hasOfficialLrc || !string.IsNullOrWhiteSpace(song.PlainLyrics)))
        {
            // The AI version stood for the official words re-timed. This one does not improve on them (the
            // alignment failed, the words changed meanwhile, or the audio heard the LRC in place), so the
            // official words take its place.
            song.PreferredLyricsSource = PreferredLyricsSource.Lrclib;
            demoted = true;
        }

        // The file's effective lyrics changed when the AI version is (or just stopped being) the default, so
        // the built destination is re-tagged.
        var retagQueued = false;
        if ((song.PreferredLyricsSource == PreferredLyricsSource.Transcribed || demoted)
            && song.LibraryBuildStatus == LibraryBuildStatus.Done)
        {
            song.RequeueForRetag();
            retagQueued = true;
        }

        return new TranscriptionApplied(promoted, retagQueued);
    }
}
