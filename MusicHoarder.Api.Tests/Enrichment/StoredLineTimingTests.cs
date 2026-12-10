using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class StoredLineTimingTests
{
    private const string OfficialLrc = "[00:10.00]first line\n[00:14.00]second line\n[00:18.00]third line\n[00:22.00]fourth line";

    private static SongMetadata Song() => new()
    {
        SourcePath = "/x.mp3",
        FileName = "x.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        LyricsStatus = LyricsStatus.Fetched,
        SyncedLyrics = OfficialLrc,
        PlainLyrics = "first line\nsecond line\nthird line\nfourth line",
    };

    private static LyricsLineTiming Retimed() => new(LineTimingVerdict.Retimed,
    [
        new TimedLyricLine("first line", 10, 15.2, 2, 2, 2),
        new TimedLyricLine("second line", 14, null, 0, 0, 2),
        new TimedLyricLine("third line", 18, 23.25, 2, 1, 2),
        new TimedLyricLine("fourth line", 22, 61.5, 2, 2, 2),
    ]);

    private static void ApplyResync(SongMetadata song, LyricsLineTiming timing) => LyricsResync.Apply(
        song,
        new TranscriptionResult(
            "[00:15.20]first line\n[00:19.00]second line\n[00:23.25]third line\n[01:01.50]fourth line",
            song.PlainLyrics, "whisper-test", AlignedToReference: true, LineTiming: timing),
        song.LyricsTextChangedAtUtc);

    [Fact]
    public void a_resync_stores_each_lines_evidence_beside_the_official_lrc_without_touching_it()
    {
        var song = Song();

        ApplyResync(song, Retimed());

        Assert.Equal(OfficialLrc, song.SyncedLyrics);
        var stored = StoredLineTiming.FromJson(song.LyricsLineTimingJson);
        Assert.NotNull(stored);
        Assert.Equal("whisper-test", stored!.Model);
        Assert.Equal(LineTimingVerdict.Retimed, stored.Verdict);
        Assert.Equal(Retimed().Lines, stored.Lines);
    }

    [Fact]
    public void the_ai_view_gets_the_official_lines_with_only_the_heard_ones_timed()
    {
        var song = Song();
        ApplyResync(song, Retimed());

        Assert.Equal(
            "[mh:untimed-lines]\n[00:15.20]first line\nsecond line\n[00:23.25]third line\n[01:01.50]fourth line",
            StoredLineTiming.PartialLrcFor(song));
    }

    [Fact]
    public void a_constant_shift_of_the_lrc_keeps_the_timing_but_changed_words_retire_it()
    {
        var song = Song();
        ApplyResync(song, Retimed());

        song.SyncedLyrics = "[00:11.00]first line\n[00:15.00]second line\n[00:19.00]third line\n[00:23.00]fourth line";
        Assert.NotNull(StoredLineTiming.PartialLrcFor(song));

        song.SyncedLyrics = "[00:10.00]first line\n[00:14.00]a different second line\n[00:18.00]third line\n[00:22.00]fourth line";
        Assert.Null(StoredLineTiming.PartialLrcFor(song));
    }

    [Fact]
    public void a_confirmed_lrc_or_a_transcription_of_other_words_shows_no_partial_lrc()
    {
        var confirmed = Song();
        ApplyResync(confirmed, Retimed() with { Verdict = LineTimingVerdict.Confirmed });
        Assert.Null(StoredLineTiming.PartialLrcFor(confirmed));

        var guessed = Song();
        LyricsResync.Apply(
            guessed,
            new TranscriptionResult("[00:15.20]first lime", "first lime", "whisper-test", AlignedToReference: false, LineTiming: Retimed()),
            guessed.LyricsTextChangedAtUtc);
        Assert.Null(StoredLineTiming.PartialLrcFor(guessed));
    }

    [Fact]
    public void a_new_transcription_without_timing_or_a_reset_replaces_it()
    {
        var song = Song();
        ApplyResync(song, Retimed());

        LyricsResync.Apply(
            song, new TranscriptionResult("[00:15.20]first line", song.PlainLyrics, "whisper-test", AlignedToReference: true), song.LyricsTextChangedAtUtc);
        // Recorded as heard too little, so the old timing is gone and the backfill does not take the song again.
        var stored = StoredLineTiming.FromJson(song.LyricsLineTimingJson);
        Assert.Equal(LineTimingVerdict.Insufficient, stored?.Verdict);
        Assert.Empty(stored!.Lines);
        Assert.Null(StoredLineTiming.PartialLrcFor(song));

        ApplyResync(song, Retimed());
        song.ResetTranscription();
        Assert.Null(song.LyricsLineTimingJson);
    }

    [Fact]
    public void unreadable_json_is_treated_as_no_timing()
    {
        Assert.Null(StoredLineTiming.FromJson("{not json"));
        Assert.Null(StoredLineTiming.FromJson(null));
    }
}
