using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// The paid half of lyrics timing validation: one short transcribed window, and what it lets us conclude.
/// The transcriber is faked, so these tests are really about the reasoning — does a correct LRC survive,
/// does a uniformly shifted one get measured rather than condemned, and does a genuinely mistimed one get
/// refused rather than "repaired" into something equally wrong.
/// </summary>
public class LyricsTimingProbeTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-probe-tests");

    public void Dispose()
    {
        try { _tmpDir.Delete(recursive: true); }
        catch { /* best-effort */ }
        GC.SuppressFinalize(this);
    }

    private const double TrackSeconds = 220;
    private const double LrcGap = 5;
    private const double LrcFirstLineAt = 10;

    /// <summary>Where the default options open the first window of a <see cref="TrackSeconds"/> track (0.45).</summary>
    private const double FirstWindowStart = TrackSeconds * 0.45;

    /// <summary>
    /// Forty five-word lines whose every word is unique. Distinct words on purpose: a real lyric repeats
    /// itself constantly and that ambiguity is a separate problem (the reason the probe confirms the LRC's
    /// own hypothesis before it goes looking), so these tests hold it fixed and exercise the timing logic.
    /// </summary>
    private static readonly string[] LineTexts = Enumerable.Range(0, 40)
        .Select(i => string.Join(' ', Enumerable.Range(0, 5).Select(w => $"w{i}x{w}")))
        .ToArray();

    private static string BuildLrc(double firstAt = LrcFirstLineAt, double gap = LrcGap)
        => BuildLrc(LineTexts, firstAt, gap);

    private static string BuildLrc(IReadOnlyList<string> texts, double firstAt = LrcFirstLineAt, double gap = LrcGap)
        => string.Join('\n', texts.Select((t, i) => Tag(firstAt + (i * gap)) + t));

    /// <summary>
    /// <see cref="LineTexts"/> with a two-line chorus sung three times, a minute apart: lines 10-11, 22-23 and
    /// 34-35, which the LRC puts at 0:60, 2:00 and 3:00. The default probe window (0:99-2:09 of a 220s track)
    /// holds the second one.
    /// </summary>
    private static readonly string[] ChorusTexts = LineTexts
        .Select((t, i) => (i % 12) switch
        {
            10 => "c0 c1 c2 c3 c4",
            11 => "c5 c6 c7 c8 c9",
            _ => t,
        })
        .ToArray();

    private static string Tag(double seconds)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"[{(int)(seconds / 60):00}:{seconds % 60:00.00}]");

    /// <summary>The words a perfect transcript of the window would contain, on the audio's true clock.</summary>
    private static List<TimedWord> WordsForWindow(double windowStart, double windowLength, double trueFirstAt, double gap)
        => WordsForWindow(LineTexts, windowStart, windowLength, trueFirstAt, gap);

    private static List<TimedWord> WordsForWindow(
        IReadOnlyList<string> texts, double windowStart, double windowLength, double trueFirstAt, double gap)
    {
        var words = new List<TimedWord>();
        for (var i = 0; i < texts.Count; i++)
        {
            var lineStart = trueFirstAt + (i * gap);
            var tokens = texts[i].Split(' ');
            for (var t = 0; t < tokens.Length; t++)
            {
                var at = lineStart + (t * 0.4);
                if (at >= windowStart && at < windowStart + windowLength)
                    words.Add(new TimedWord(tokens[t], at, at + 0.4));
            }
        }
        return words;
    }

    private sealed class FakeTranscriber(Func<double, double, List<TimedWord>> words) : ILyricsTranscriptionService
    {
        public bool IsConfigured => true;

        public Task<TranscriptionResult> TranscribeAsync(SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null)
            => throw new NotSupportedException("The probe never asks for a whole-song transcription.");

        public Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
            string audioFilePath, double startSeconds, double lengthSeconds, string? promptText = null, CancellationToken ct = default,
            Func<CancellationToken, Task>? beforeRetry = null)
            => Task.FromResult<IReadOnlyList<TimedWord>>(words(startSeconds, lengthSeconds));
    }

    private static LyricsTimingOptions Options() => new();

    private LyricsTimingProbe NewProbe(Func<double, double, List<TimedWord>> words, LyricsTimingOptions? opts = null)
    {
        var options = new StaticOptionsMonitor<LyricsTimingOptions>(opts ?? Options());
        return new LyricsTimingProbe(
            new FakeTranscriber(words),
            TestBudget.Over(NewDb(), opts ?? Options()),
            options,
            NullLogger<LyricsTimingProbe>.Instance);
    }

    private static MusicHoarderDbContext NewDb() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private SongMetadata NewSong(string lrc, int durationSeconds = (int)TrackSeconds)
    {
        var path = Path.Combine(_tmpDir.FullName, $"{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(path, [0x00]);
        return new SongMetadata
        {
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Test Artist",
            Title = "Test Song",
            DurationSeconds = durationSeconds,
            SyncedLyrics = lrc,
        };
    }

    [Fact]
    public async Task an_lrc_that_matches_the_audio_is_confirmed()
    {
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, LrcFirstLineAt, LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Ok, result!.Status);
        Assert.True(Math.Abs(result.OffsetSeconds) <= 1.5);
    }

    [Fact]
    public async Task a_uniformly_late_lrc_is_measured_and_marked_repairable()
    {
        // The LRC says the first line lands at 0:10; the audio actually sings it at 0:25, all the way through.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt: 25, gap: LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Corrected, result!.Status);
        Assert.Equal(15, result.OffsetSeconds, precision: 0);
    }

    [Fact]
    public async Task the_measured_offset_repairs_the_lrc_without_touching_the_words()
    {
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt: 25, gap: LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);
        LyricsTimingCheckService.ApplyProbeResult(song, result!, Options());

        Assert.Equal(LyricsSyncStatus.Corrected, song.LyricsSyncStatus);
        var repaired = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);
        Assert.Equal(25, repaired[0].Start, precision: 0);
        // Same lines, same order, same text — only the clock moved.
        Assert.Equal(LineTexts, repaired.Select(l => l.Text));
        // And the song now reports itself as AI-enhanced rather than human-timed.
        Assert.Equal(LyricsProvenance.AiEnhanced, song.LyricsProvenance);
    }

    [Fact]
    public async Task an_lrc_that_runs_at_a_different_pace_is_refused_rather_than_shifted()
    {
        // A slower recording: its lines fall 9s apart where the LRC claims 5s, so the error grows line by
        // line inside the window and no single shift fixes it. Repairing this by shifting would trade one
        // wrong timing for another, so the probe must refuse rather than "fix" it.
        //
        // Note the scale that is needed: over a 30-second window a SMALL pace difference is arithmetically
        // indistinguishable from a constant offset, and the probe honestly reports it as one. That case is
        // caught earlier and for free — two recordings at different tempos have different lengths, which is
        // the LRCLIB duration check in LyricsTimingValidator.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt: LrcFirstLineAt, gap: 9));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
        Assert.Contains("different edit", result.Issue);
    }

    [Fact]
    public async Task a_repeated_chorus_heard_in_a_noisy_window_does_not_shift_a_correct_lrc()
    {
        // The LRC is right. But in the first window the transcript caught only the chorus (the verse around it
        // was mumbled past), too little of the claimed lines for the LRC to be confirmed there. Looking the
        // chorus up in the whole lyric finds its first occurrence a minute earlier, which reads as "the audio
        // is 60s late". The second window hears the song cleanly.
        var lrc = BuildLrc(ChorusTexts);
        var song = NewSong(lrc);
        var probe = NewProbe((start, len) =>
        {
            var heard = WordsForWindow(ChorusTexts, start, len, LrcFirstLineAt, LrcGap);
            return start == FirstWindowStart ? heard.Where(w => w.Word.StartsWith('c')).ToList() : heard;
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);
        LyricsTimingCheckService.ApplyProbeResult(song, result!, Options());

        Assert.NotEqual(LyricsSyncStatus.Corrected, result!.Status);
        Assert.Equal(lrc, song.SyncedLyrics);
    }

    [Fact]
    public async Task a_chorus_matched_to_the_wrong_repeat_is_never_shifted_whatever_else_is_heard()
    {
        // Both transcripts miss the verses and catch only a chorus. Wherever the probe listens, the chorus
        // words fit the original timing as well as the shifted one, so they can never reject the original.
        double[] starts = [55, 65, 109, 113, 117, 122, 127, 132, 162, 167, 182, 187, 190, 195, 200, 205, 227, 232];
        var texts = LineTexts.Take(starts.Length).ToArray();
        texts[4] = "either a1 a2 a3 a4";
        texts[5] = "sing b1 b2 b3 b4";
        texts[8] = "neither a1 a2 a3 a4";
        texts[9] = "sang b1 b2 b3 b4";
        texts[16] = texts[10];
        texts[17] = texts[11];
        var lrc = string.Join('\n', starts.Select((time, i) => Tag(time) + texts[i]));
        var song = NewSong(lrc, durationSeconds: 240);
        var probe = NewProbe((start, len) => start < 180
            ? [.. Hear(8, starts[4]), .. Hear(9, starts[5])]
            : [.. Hear(10, starts[10]), .. Hear(11, starts[11])]);

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);
        LyricsTimingCheckService.ApplyProbeResult(song, result!, Options());

        Assert.NotEqual(LyricsSyncStatus.Corrected, result!.Status);
        Assert.Equal(lrc, song.SyncedLyrics);

        IEnumerable<TimedWord> Hear(int line, double time) => texts[line].Split(' ').Select((word, i) =>
            new TimedWord(word, time + i * 0.4, time + (i + 1) * 0.4));
    }

    [Theory]
    [InlineData(LrcFirstLineAt + 40)] // last line 40s past its stamp: 3:45 in a 3:40 track
    [InlineData(LrcFirstLineAt + 16)] // a second past the end: no slack
    [InlineData(LrcFirstLineAt - 11)] // first line a second before the track starts
    public async Task a_shift_that_would_move_lines_outside_the_track_is_refused(double trueFirstAt)
    {
        // A clean, consistent shift in every window, but the shifted lines would not fit this recording: the
        // lyrics belong to one of a different length.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt, LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
    }

    [Fact]
    public async Task blank_timestamp_lines_do_not_block_a_proven_shift()
    {
        // A screen-clear at 0:00 and an end marker past the end of the track carry no words, so they say
        // nothing about where the sung lines belong. The sung lines are 5s late and fit once moved.
        var lrc = "[00:00.00]\n" + BuildLrc() + "\n[03:55.00]";
        var song = NewSong(lrc);
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt: LrcFirstLineAt - 5, gap: LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Corrected, result!.Status);
        Assert.Equal(-5, result.OffsetSeconds, precision: 0);
    }

    [Fact]
    public async Task a_shift_the_second_window_cannot_confirm_is_refused()
    {
        // The first window proves a clean 15s offset, but the second hears no singing at all.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) =>
            start == FirstWindowStart ? WordsForWindow(start, len, trueFirstAt: 25, gap: LrcGap) : []);

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
    }

    [Fact]
    public async Task windows_that_disagree_leave_the_song_suspect_rather_than_ok()
    {
        // The first window hears every line 15s late; the second hears them where the LRC says. The windows
        // contradict each other, which is neither a proven shift nor a confirmed LRC.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, start == FirstWindowStart ? 25 : LrcFirstLineAt, LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
    }

    [Fact]
    public async Task a_weak_match_is_never_used_to_shift_the_lyrics()
    {
        // Lyrics from a different recording: ten words of each window happen to line up 15s out, and the other
        // thirty the transcript heard are nowhere in the LRC. Too little agreement to rewrite every timestamp on.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) =>
        {
            var matching = WordsForWindow(start, len, trueFirstAt: 25, gap: LrcGap).Take(10).ToList();
            var after = matching[^1].End;
            var other = Enumerable.Range(0, 30)
                .Select(k => new TimedWord($"other{k}", after + (k * 0.4), after + (k * 0.4) + 0.4));
            return [.. matching, .. other];
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
    }

    [Fact]
    public async Task a_track_too_short_for_a_second_window_is_never_shifted()
    {
        // 50 seconds cannot hold two separate 30-second windows, so a shift could never be proven twice.
        var texts = LineTexts.Take(8).ToArray();
        var song = NewSong(BuildLrc(texts, firstAt: 2), durationSeconds: 50);
        var probe = NewProbe((start, len) => WordsForWindow(texts, start, len, trueFirstAt: 7, gap: LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Corrected, result!.Status);
    }

    [Fact]
    public async Task no_second_window_is_paid_for_when_no_other_part_of_the_track_could_decide()
    {
        // Eight lines, all near the first window. Every other stretch of the track holds too few lines under
        // either timing to prove or refute anything, so listening there would be paid-for silence.
        var windows = 0;
        var texts = LineTexts.Take(8).ToArray();
        var song = NewSong(BuildLrc(texts, firstAt: 95));
        var probe = NewProbe((start, len) =>
        {
            windows++;
            return WordsForWindow(texts, start, len, trueFirstAt: 110, gap: LrcGap);
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
        Assert.Equal(1, windows);
    }

    [Fact]
    public async Task lines_scattered_around_the_lrc_timing_are_not_confirmed()
    {
        // The window holds lines 18-23, which the transcript hears 3s late, 3s late, on time, on time, 3s early
        // and 3s early. Their median error is zero, but four of the six lines are out by more than the
        // tolerance: that is a sloppily timed LRC, not a confirmed one.
        double[] errors = [3, 3, 0, 0, -3, -3];
        var song = NewSong(BuildLrc());
        var probe = NewProbe((_, _) => errors.SelectMany((error, k) =>
        {
            var line = 18 + k;
            var at = LrcFirstLineAt + (line * LrcGap) + error;
            return LineTexts[line].Split(' ').Select((word, j) => new TimedWord(word, at + (j * 0.4), at + ((j + 1) * 0.4)));
        }).ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
        Assert.NotEqual(LyricsSyncStatus.Corrected, result.Status);
    }

    [Fact]
    public async Task an_edit_whose_error_crosses_zero_later_in_the_track_is_not_called_ok()
    {
        // A recording 10% faster than the LRC, with a longer intro: its lines land 7s late around the first
        // window and on time near the three-quarter mark. The second window agreeing with the LRC does not
        // undo what the first one measured.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt: LrcFirstLineAt + 16.5, gap: LrcGap * 0.9));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
    }

    [Fact]
    public async Task a_confirmed_lrc_costs_one_window()
    {
        var windows = 0;
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) =>
        {
            windows++;
            return WordsForWindow(start, len, LrcFirstLineAt, LrcGap);
        });

        await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.Equal(1, windows);
    }

    [Fact]
    public async Task an_offset_measured_with_the_last_of_the_budget_is_still_a_verdict()
    {
        // One window's worth of budget left. The probe spends it, cannot pay for the second window, and must
        // come back with what it heard: a verdict the sweep records, not a rate-limit that leaves the spent
        // audio unaccounted for and the song first in line to be paid for again.
        var opts = Options();
        opts.AudioSecondsPerHour = 30;
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt: 25, gap: LrcGap), opts);

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
        Assert.True(result.SpentBudget);
    }

    [Fact]
    public async Task a_length_known_only_in_milliseconds_counts_as_known()
    {
        var windowStarts = new List<double>();
        var song = NewSong(BuildLrc());
        song.DurationSeconds = null;
        song.DurationMs = (int)(TrackSeconds * 1000);
        var probe = NewProbe((start, len) =>
        {
            windowStarts.Add(start);
            return WordsForWindow(start, len, trueFirstAt: 25, gap: LrcGap);
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.Equal(FirstWindowStart, windowStarts[0]);
        Assert.Equal(LyricsSyncStatus.Corrected, result!.Status);
    }

    [Fact]
    public async Task a_sparse_refrain_does_not_pull_a_correct_lrc_onto_another_repeat()
    {
        // Each refrain is sung twice: alone, then 40s later after a two-word lead-in. The LRC is right. The
        // transcript catches only the refrain words of the second singing, without its lead-in. Those words
        // fit the earlier, lead-in-less singing 40s before just as well, and they spill past the end of the
        // short verse line stamped right before them. Neither may count as evidence for a 40s shift.
        var lines = new List<(double Start, string Text)>();
        var transcribed = new List<TimedWord>();
        AddRefrain("a", 143);
        AddRefrain("b", 283);
        var lrc = LrcBuilder.Format(lines.OrderBy(l => l.Start).ToList());
        var song = NewSong(lrc, durationSeconds: 400);
        var probe = NewProbe((start, len) => transcribed.Where(w => w.Start >= start && w.Start < start + len).ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);
        LyricsTimingCheckService.ApplyProbeResult(song, result!, Options());

        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
        Assert.Equal(lrc, song.SyncedLyrics);

        void AddRefrain(string section, int firstTime)
        {
            for (var i = 0; i < 3; i++)
            {
                var stamp = firstTime + (10 * i);
                var refrain = Enumerable.Range(0, 5).Select(w => $"{section}{i}refrain{w}").ToArray();
                var verse = Enumerable.Range(0, 10).Select(w => $"{section}{i}verse{w}");
                lines.Add((stamp, string.Join(' ', refrain)));
                lines.Add((stamp + 38, string.Join(' ', verse)));
                lines.Add((stamp + 40, $"intro{section}{i} heading{section}{i} " + string.Join(' ', refrain)));
                transcribed.AddRange(refrain.Select((word, j) =>
                    new TimedWord(word, stamp + 40.4 + (j * 0.3), stamp + 40.7 + (j * 0.3))));
            }
        }
    }

    [Theory]
    [InlineData(new[] { 3.0, 0, 0, 0, -3, -3 })]
    [InlineData(new[] { 2.0, 2, 0, 0, -2, -2 })]
    public async Task timing_that_is_right_on_average_but_not_line_by_line_is_never_ok(double[] errors)
    {
        // Lines 18-23 heard this far from their stamps. The words sit around the LRC's timing on average, so
        // the whole-lyric match lands near zero, but too few lines are where the LRC says. An Ok is permanent
        // (the song is never probed or re-synced again), so it needs positive evidence line by line.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((_, _) => errors.SelectMany((error, k) =>
        {
            var line = 18 + k;
            var at = LrcFirstLineAt + (line * LrcGap) + error;
            return LineTexts[line].Split(' ').Select((word, j) => new TimedWord(word, at + (j * 0.6), at + ((j + 1) * 0.6)));
        }).ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
    }

    [Fact]
    public async Task short_lines_seconds_out_among_well_timed_long_ones_are_never_ok()
    {
        // Two-word lines stamped 3s from where they are sung, between eight-word lines stamped exactly. Most
        // WORDS are on time, so a word-level match says "zero offset, no spread"; most of the short LINES are
        // wrong, and a line is what the player highlights.
        var texts = Enumerable.Range(0, 40)
            .Select(i => i % 2 == 0
                ? string.Join(' ', Enumerable.Range(0, 8).Select(w => $"long{i}x{w}"))
                : $"short{i}a short{i}b")
            .ToArray();
        var song = NewSong(BuildLrc(texts));
        var probe = NewProbe((start, len) =>
        {
            var heard = new List<TimedWord>();
            for (var i = 0; i < texts.Length; i++)
            {
                var at = LrcFirstLineAt + (i * LrcGap) + (i % 2 == 0 ? 0 : i % 4 == 1 ? 3 : -3);
                heard.AddRange(texts[i].Split(' ').Select((word, j) => new TimedWord(word, at + (j * 0.3), at + ((j + 1) * 0.3))));
            }
            return heard.Where(w => w.Start >= start && w.Start < start + len).OrderBy(w => w.Start).ToList();
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Fact]
    public async Task a_window_mostly_of_other_lyrics_is_never_ok()
    {
        // Lines 18-19 are sung where the LRC says; lines 20-23 are replaced by words that are in no line at
        // all (a different recording's verse). Two well-timed lines out of six is not a confirmed LRC.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => Enumerable.Range(18, 6).SelectMany(line =>
        {
            var at = LrcFirstLineAt + (line * LrcGap);
            var words = line < 20 ? LineTexts[line].Split(' ') : Enumerable.Range(0, 5).Select(w => $"other{line}x{w}").ToArray();
            return words.Select((word, j) => new TimedWord(word, at + (j * 0.4), at + ((j + 1) * 0.4)));
        }).ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Fact]
    public async Task a_weak_match_near_zero_is_never_ok()
    {
        // Ten words of the window are the LRC's, on time; twenty are not in the lyric at all.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) =>
        {
            var matching = WordsForWindow(start, len, LrcFirstLineAt, LrcGap).Take(10).ToList();
            var after = matching[^1].End;
            return [.. matching, .. Enumerable.Range(0, 20).Select(k => new TimedWord($"other{k}", after + (k * 0.4), after + (k * 0.4) + 0.4))];
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Theory]
    [InlineData(220, 219800, 25.32)]
    [InlineData(null, 219937, 25.336)]
    public async Task a_saved_shift_never_runs_past_the_tracks_exact_length(int? seconds, int milliseconds, double trueFirstAt)
    {
        // The shift would put the last line within a fraction of a second of the end. Whole seconds overstate
        // the length when milliseconds are known, and the LRC is saved to the centisecond, so the check must
        // use the exact length and the timestamps as they will be written.
        var song = NewSong(BuildLrc());
        song.DurationSeconds = seconds;
        song.DurationMs = milliseconds;
        var probe = NewProbe((start, len) => WordsForWindow(start, len, trueFirstAt, LrcGap)
            .Where(w => w.Start < milliseconds / 1000.0).ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);
        LyricsTimingCheckService.ApplyProbeResult(song, result!, Options());

        Assert.True(LyricsTimingValidator.ParseLrc(song.SyncedLyrics)[^1].Start <= milliseconds / 1000.0, $"{result}");
    }

    [Fact]
    public async Task a_slow_drift_is_checked_far_from_the_first_window_not_beside_it()
    {
        // A recording 3% slower than the LRC, with a longer intro. Within 30 seconds a 3% drift looks like a
        // constant offset, and a second window just beside the first agrees with it. Only a window far away
        // shows the error growing; that is where the shift must be checked.
        var texts = LineTexts.Take(30).ToArray();
        var song = NewSong(BuildLrc(texts, firstAt: 70), durationSeconds: 230);
        var probe = NewProbe((start, len) => WordsForWindow(texts, start, len, trueFirstAt: 78.5, gap: LrcGap * 1.03));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Suspect, result!.Status);
    }

    [Fact]
    public async Task a_line_repeated_back_to_back_is_never_used_to_shift()
    {
        // Lines 20 and 21 are the same words, sung back to back. The window hears them once, thinly. Which of
        // the two it heard is undecidable, and the two answers differ by a line's length.
        var texts = LineTexts.ToArray();
        texts[21] = texts[20];
        var lrc = BuildLrc(texts);
        var song = NewSong(lrc);
        var probe = NewProbe((start, len) => WordsForWindow(texts, start, len, LrcFirstLineAt, LrcGap)
            .Where(w => w.Start >= 115 && w.Start < 117).ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Corrected, result!.Status);
    }

    [Fact]
    public async Task a_window_of_chorus_alone_never_vouches_for_the_lrc()
    {
        // Every line in the window is sung again later. Heard right where the LRC puts them, they would be
        // heard just as well had the LRC put them at the later repeat, so they cannot confirm either timing.
        var texts = LineTexts.ToArray();
        for (var i = 18; i <= 23; i++)
            texts[i] = texts[i + 14];
        var song = NewSong(BuildLrc(texts));
        var probe = NewProbe((start, len) => WordsForWindow(texts, start, len, LrcFirstLineAt, LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Fact]
    public async Task the_second_window_passes_over_a_chorus_that_could_never_confirm_the_shift()
    {
        // Lines 0-13 and 26-39 are the same chorus; only the middle of the song is verse. The window furthest
        // from the first is all chorus, where no shift can be confirmed; the second window must be a verse one.
        var texts = LineTexts.ToArray();
        for (var i = 0; i <= 13; i++)
            texts[i] = texts[i + 26];
        var song = NewSong(BuildLrc(texts));
        var probe = NewProbe((start, len) => WordsForWindow(texts, start, len, trueFirstAt: 25, gap: LrcGap));

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Corrected, result!.Status);
        Assert.Equal(15, result.OffsetSeconds, precision: 0);
    }

    [Theory]
    [InlineData(new[] { 19, 21 }, 3.0)]
    [InlineData(new[] { 19, 21 }, 7.0)]
    [InlineData(new[] { 19, 21, 23 }, 2.5)]
    public async Task a_word_already_heard_in_one_line_never_places_the_next(int[] late, double by)
    {
        // The late lines open with the word the line before them ends on, and that line runs long, so the
        // shared word is heard within tolerance of the late line's stamp. It belongs to the line before; it
        // says nothing about where the late line starts, and the late line is heard well away from its stamp.
        var texts = LineTexts.ToArray();
        foreach (var i in late)
        {
            texts[i - 1] += $" long{i}a long{i}b long{i}c";
            texts[i] = string.Join(' ', texts[i - 1].Split(' ')[^1..].Concat(texts[i].Split(' ').Skip(1)));
        }
        var song = NewSong(BuildLrc(texts));
        var probe = NewProbe((start, len) => Enumerable.Range(18, 6)
            .SelectMany(line =>
            {
                var at = LrcFirstLineAt + (line * LrcGap) + (late.Contains(line) ? by : 0);
                return texts[line].Split(' ').Select((word, j) => new TimedWord(word, at + (j * 0.6), at + (j * 0.6) + 0.5));
            })
            .Where(w => w.Start >= start && w.Start < start + len)
            .OrderBy(w => w.Start)
            .ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Fact]
    public async Task a_window_mostly_of_unrelated_singing_is_never_ok_however_well_the_claimed_lines_align()
    {
        // Lines 18-20 are sung on time; then thirty words that are in no line fill line 23's slot. Two thirds
        // of what was heard does not belong to the lyric.
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) =>
        {
            var heard = WordsForWindow(start, len, LrcFirstLineAt, LrcGap).Where(w => w.Start < 115).ToList();
            heard.AddRange(Enumerable.Range(0, 30).Select(k => new TimedWord($"other{k}", 125 + (k * 0.13), 125.1 + (k * 0.13))));
            return heard.Where(w => w.Start < start + len).ToList();
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Fact]
    public async Task two_claimed_lines_among_unrelated_singing_are_never_ok()
    {
        // The LRC has a gap after 1:45 (an instrumental, it says); the audio sings thirty words of something
        // else there. The two claimed lines before the gap fit, but a quarter of the window is no proof.
        var texts = LineTexts;
        var lrc = string.Join('\n', texts.Select((t, i) => Tag(i < 20 ? LrcFirstLineAt + (i * LrcGap) : 140 + ((i - 20) * LrcGap)) + t));
        var song = NewSong(lrc);
        var probe = NewProbe((start, len) =>
        {
            var heard = new List<TimedWord>();
            foreach (var line in new[] { 18, 19 })
            {
                var at = LrcFirstLineAt + (line * LrcGap);
                heard.AddRange(texts[line].Split(' ').Select((word, j) => new TimedWord(word, at + (j * 0.4), at + ((j + 1) * 0.4))));
            }
            heard.AddRange(Enumerable.Range(0, 30).Select(k => new TimedWord($"other{k}", 110 + (k * 0.6), 110.4 + (k * 0.6))));
            return heard.Where(w => w.Start >= start && w.Start < start + len).ToList();
        });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Fact]
    public async Task lines_scattered_to_the_edge_of_tolerance_are_never_ok()
    {
        // Each line 1.4s either side of its stamp, just inside tolerance, and line 20 sung 4.8s late with its
        // opening words lost. Lines that disagree with each other by nearly three seconds are not a confirmed
        // timing, whatever each one alone would pass.
        var errors = new Dictionary<int, double> { [18] = 1.4, [19] = -1.4, [20] = 4.8, [21] = 1.4, [22] = -1.4, [23] = 1.4 };
        var song = NewSong(BuildLrc());
        var probe = NewProbe((start, len) => errors
            .SelectMany(e =>
            {
                var at = LrcFirstLineAt + (e.Key * LrcGap) + e.Value;
                return LineTexts[e.Key].Split(' ')
                    .Select((word, j) => new TimedWord(word, at + (j * 0.4), at + ((j + 1) * 0.4)))
                    .Skip(e.Key == 20 ? 2 : 0);
            })
            .Where(w => w.Start >= start && w.Start < start + len)
            .OrderBy(w => w.Start)
            .ToList());

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.NotEqual(LyricsSyncStatus.Ok, result!.Status);
    }

    [Fact]
    public void a_line_sharing_its_timestamp_is_never_contradicted_by_its_partners_words()
    {
        // A duet: each pair of lines is stamped at the same moment, and the transcript caught only the second
        // voice. The first line's slot ends where the next line starts, so it holds nothing and cannot be
        // contradicted by the other voice's words.
        var sung = new List<LrcLine>();
        var heard = new List<TimedWord>();
        foreach (var at in new[] { 100.0, 105, 110, 115 })
        {
            sung.Add(new LrcLine(at, $"first{at}a first{at}b first{at}c first{at}d"));
            sung.Add(new LrcLine(at, $"second{at}a second{at}b second{at}c second{at}d"));
            heard.AddRange(Enumerable.Range(0, 4).Select(j => new TimedWord($"second{at}{(char)('a' + j)}", at + 0.2 + (j * 0.25), at + 0.4 + (j * 0.25))));
        }

        var fit = LyricsTimingEvidence.Fit(sung, heard, 99, 129, 0, Options());

        Assert.Equal(0, fit.Contradicted);
    }

    [Fact]
    public async Task an_instrumental_window_says_nothing_either_way()
    {
        var song = NewSong(BuildLrc());
        var probe = NewProbe((_, _) => []);

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(result);
        Assert.Equal(LyricsSyncStatus.Unverifiable, result!.Status);
        // It still cost a window, so the caller must count the attempt.
        Assert.True(result.SpentBudget);
    }

    [Fact]
    public async Task the_probe_stops_once_the_audio_budget_is_spent()
    {
        var opts = Options();
        opts.AudioSecondsPerHour = 30;      // exactly one window
        opts.ProbeWindowSeconds = 30;
        var probe = NewProbe((start, len) => WordsForWindow(start, len, LrcFirstLineAt, LrcGap), opts);

        var first = await probe.ProbeAsync(NewSong(BuildLrc()), NewSong(BuildLrc()).SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.NotNull(first);
        // Not a verdict: out of budget is "we did not look", never "the lyrics are fine".
        await Assert.ThrowsAsync<TranscriptionRateLimitedException>(
            () => probe.ProbeAsync(NewSong(BuildLrc()), NewSong(BuildLrc()).SourcePath!, TranscriptionPurpose.TimingProbe));
    }

    [Fact]
    public async Task a_song_with_no_synced_lyrics_is_never_probed()
    {
        var probed = false;
        var song = NewSong(lrc: string.Empty);
        var probe = NewProbe((start, len) => { probed = true; return WordsForWindow(start, len, LrcFirstLineAt, LrcGap); });

        var result = await probe.ProbeAsync(song, song.SourcePath!, TranscriptionPurpose.TimingProbe);

        Assert.Equal(LyricsSyncStatus.Unverifiable, result!.Status);
        Assert.False(probed);
    }
}

/// <summary>Minimal <see cref="IOptionsMonitor{T}"/> over a fixed value, for tests that do not reconfigure.</summary>
internal sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
