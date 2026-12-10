using MusicHoarder.Api.Enrichment;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// The line timer's contract is precision first: a timed line is where it is sung, and a line that was not
/// heard stays untimed. These tests build songs whose true timing is known (a recording that differs from its
/// LRC in the ways LRCLIB entries really do) and check both halves.
/// </summary>
public class LyricsLineTimerTests
{
    private const double Tolerance = 1.0;
    private const double WordGap = 0.35;

    private static readonly string[] Vocabulary =
    [
        "light", "night", "river", "fire", "heart", "dream", "cold", "gold", "rain", "train", "home", "alone",
        "dance", "chance", "road", "stone", "wild", "child", "sky", "fly", "sea", "free", "time", "line",
        "shadow", "window", "morning", "evening", "summer", "winter", "silver", "thunder", "broken", "open",
        "falling", "calling", "money", "honey", "city", "pretty", "lonely", "only", "ocean", "motion",
        "forever", "never", "maybe", "baby", "tonight", "alright", "running", "coming", "hold", "told",
    ];

    /// <summary>A song as sung: each LRC line's true start, or null when the recording leaves it out.</summary>
    private sealed record Song(List<LrcLine> Lrc, double?[] TrueStart, List<TimedWord> Words);

    /// <summary>
    /// Builds a recording from line texts: line i is sung at <paramref name="sungAt"/>[i] (null = not sung), word
    /// by word, and its LRC line is stamped at <paramref name="lrcAt"/>[i].
    /// </summary>
    private static Song Build(
        IReadOnlyList<string> texts, IReadOnlyList<double> lrcAt, IReadOnlyList<double?> sungAt,
        IReadOnlyList<(double At, string Text)>? extraSung = null)
    {
        var lrc = texts.Select((t, i) => new LrcLine(lrcAt[i], t)).ToList();
        var sung = new List<(double At, string Text)>();
        for (var i = 0; i < texts.Count; i++)
            if (sungAt[i] is { } at)
                sung.Add((at, texts[i]));
        if (extraSung is not null)
            sung.AddRange(extraSung);
        var words = sung
            .SelectMany(s => s.Text.Split(' ').Select((w, k) => new TimedWord(w, s.At + (k * WordGap), s.At + (k * WordGap) + 0.3)))
            .OrderBy(w => w.Start)
            .ToList();
        return new Song(lrc, sungAt.ToArray(), words);
    }

    private static string[] DistinctLines(int count, int seed = 1, int wordsPerLine = 5)
    {
        var rng = new Random(seed);
        var seen = new HashSet<string>();
        var lines = new List<string>();
        while (lines.Count < count)
        {
            var line = string.Join(' ', Enumerable.Range(0, wordsPerLine).Select(_ => Vocabulary[rng.Next(Vocabulary.Length)]));
            if (seen.Add(line))
                lines.Add(line);
        }
        return lines.ToArray();
    }

    private static void AssertNoWrongTiming(Song song, LyricsLineTiming timing)
    {
        Assert.Equal(song.Lrc.Count, timing.Lines.Count);
        for (var i = 0; i < timing.Lines.Count; i++)
        {
            if (timing.Lines[i].HeardStart is not { } heard)
                continue;
            Assert.True(song.TrueStart[i] is not null, $"line {i} \"{song.Lrc[i].Text}\" was never sung but was timed at {heard:0.00}");
            Assert.True(
                Math.Abs(heard - song.TrueStart[i]!.Value) <= Tolerance,
                $"line {i} \"{song.Lrc[i].Text}\" timed at {heard:0.00}, sung at {song.TrueStart[i]:0.00}");
        }
    }

    [Fact]
    public void Time_LrcMatchesTheRecording_Confirms()
    {
        var texts = DistinctLines(20);
        var at = texts.Select((_, i) => 10.0 + (i * 4)).ToArray();
        var song = Build(texts, at, at.Select(a => (double?)a).ToArray());

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Equal(LineTimingVerdict.Confirmed, timing.Verdict);
        Assert.Equal(20, timing.TimedCount);
        AssertNoWrongTiming(song, timing);
    }

    [Fact]
    public void Time_IntroTheLrcDoesNotHave_RetimesEveryHeardLine()
    {
        var texts = DistinctLines(20);
        var lrcAt = texts.Select((_, i) => 10.0 + (i * 4)).ToArray();
        var song = Build(texts, lrcAt, lrcAt.Select(a => (double?)(a + 12)).ToArray());

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Equal(LineTimingVerdict.Retimed, timing.Verdict);
        Assert.Equal(20, timing.TimedCount);
        AssertNoWrongTiming(song, timing);
    }

    [Fact]
    public void Time_VerseTheRecordingDrops_LeavesItUntimedAndRetimesTheRest()
    {
        // The LRC belongs to an edit with an extra verse: lines 8-12 are never sung, and everything after
        // them comes 20 s earlier than the LRC says.
        var texts = DistinctLines(24);
        var lrcAt = texts.Select((_, i) => 10.0 + (i * 4)).ToArray();
        var sungAt = lrcAt.Select((a, i) => i is >= 8 and <= 12 ? (double?)null : i > 12 ? a - 20 : a).ToArray();
        var song = Build(texts, lrcAt, sungAt);

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Equal(LineTimingVerdict.Retimed, timing.Verdict);
        AssertNoWrongTiming(song, timing);
        for (var i = 8; i <= 12; i++)
            Assert.Null(timing.Lines[i].HeardStart);
        Assert.True(timing.TimedCount >= 17, $"only {timing.TimedCount} lines timed");
    }

    [Fact]
    public void Time_SectionSungWithOtherWords_LeavesItUntimed()
    {
        // A live cut sings a different second verse: the LRC's lines 10-15 are replaced by other words at
        // their place in the song.
        var texts = DistinctLines(24, seed: 2);
        var other = DistinctLines(30, seed: 99).Except(texts).Take(6).ToArray();
        var lrcAt = texts.Select((_, i) => 5.0 + (i * 4)).ToArray();
        var sungAt = lrcAt.Select((a, i) => i is >= 10 and <= 15 ? (double?)null : a + 3).ToArray();
        var extra = other.Select((t, k) => (lrcAt[10 + k] + 3, t)).ToList();
        var song = Build(texts, lrcAt, sungAt, extra);

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        AssertNoWrongTiming(song, timing);
        for (var i = 10; i <= 15; i++)
            Assert.Null(timing.Lines[i].HeardStart);
    }

    [Fact]
    public void Time_RepeatedChorus_TimesEachRepetitionAtItsOwnPlace()
    {
        var verse = DistinctLines(12, seed: 3);
        var chorus = new[] { "hold me close tonight", "never let me go", "hold me close tonight", "under silver sky" };
        var texts = verse[..4].Concat(chorus).Concat(verse[4..8]).Concat(chorus).Concat(verse[8..]).Concat(chorus).ToArray();
        var lrcAt = texts.Select((_, i) => 8.0 + (i * 3.5)).ToArray();
        var song = Build(texts, lrcAt, lrcAt.Select(a => (double?)(a + 6)).ToArray());

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Equal(LineTimingVerdict.Retimed, timing.Verdict);
        AssertNoWrongTiming(song, timing);
        Assert.True(timing.TimedCount >= texts.Length - 2, $"only {timing.TimedCount} of {texts.Length} timed");
    }

    [Fact]
    public void Time_HardlyAnythingHeard_IsInsufficientAndTimesNothing()
    {
        var texts = DistinctLines(20);
        var lrcAt = texts.Select((_, i) => 10.0 + (i * 4)).ToArray();
        // Only two lines come through the transcript.
        var sungAt = lrcAt.Select((a, i) => i is 3 or 11 ? (double?)(a + 7) : null).ToArray();
        var song = Build(texts, lrcAt, sungAt);

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Equal(LineTimingVerdict.Insufficient, timing.Verdict);
        Assert.Equal(0, timing.TimedCount);
    }

    [Fact]
    public void Time_OneLineHeardOverAndOver_IsNotEnoughToTrustASection()
    {
        // Three hearings of the same hook are one witness, not three.
        var texts = new[] { "oh oh oh yeah", "first verse line here", "oh oh oh yeah", "second verse line here", "oh oh oh yeah" };
        var lrcAt = new[] { 10.0, 14, 18, 22, 26 };
        var sungAt = new double?[] { 20, null, 28, null, 36 };
        var song = Build(texts, lrcAt, sungAt);

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Equal(0, timing.TimedCount);
    }

    [Theory]
    [InlineData("oh oh oh yeah", "oh oh oh yeah!", "Oh, oh oh yeah")]
    [InlineData("oh oh oh yeah", "OH OH OH YEAH", "oh-oh oh yeah")]
    public void Time_ThePunctuationOrCaseOfOneHook_IsStillOneWitness(string first, string second, string third)
    {
        var texts = new[] { first, "first verse line here", second, "second verse line here", third };
        var lrcAt = new[] { 10.0, 14, 18, 22, 26 };
        var sungAt = new double?[] { 20, null, 28, null, 36 };
        var song = Build(texts, lrcAt, sungAt);

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Equal(0, timing.TimedCount);
    }

    [Fact]
    public void Time_NeverTimesALinePastTheEndOfTheTrack()
    {
        var texts = DistinctLines(12);
        var lrcAt = texts.Select((_, i) => 10.0 + (i * 4)).ToArray();
        var song = Build(texts, lrcAt, lrcAt.Select(a => (double?)(a + 5)).ToArray());

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words, durationSeconds: 40);

        Assert.All(timing.Lines, l => Assert.True(l.HeardStart is null or <= 40));
        Assert.True(timing.TimedCount > 0);
    }

    [Fact]
    public void Time_RecordsTheEvidenceForEachTimedLine()
    {
        var texts = DistinctLines(12);
        var lrcAt = texts.Select((_, i) => 10.0 + (i * 4)).ToArray();
        var song = Build(texts, lrcAt, lrcAt.Select(a => (double?)(a + 9)).ToArray());

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.All(timing.Lines.Where(l => l.HeardStart is not null), l =>
        {
            Assert.Equal(5, l.Words);
            Assert.Equal(5, l.Matched);
            Assert.Equal(5, l.Exact);
        });
        Assert.All(timing.Lines.Where(l => l.HeardStart is null), l => Assert.Equal(0, l.Matched));
    }

    [Fact]
    public void Time_KeepsBlankLinesUntimed()
    {
        var texts = DistinctLines(10).ToList();
        texts.Insert(5, "");
        var lrcAt = texts.Select((_, i) => 10.0 + (i * 4)).ToArray();
        var sungAt = lrcAt.Select((a, i) => i == 5 ? (double?)null : a + 4).ToArray();
        var song = Build(texts, lrcAt, sungAt);

        var timing = LyricsLineTimer.Time(song.Lrc, song.Words);

        Assert.Null(timing.Lines[5].HeardStart);
        Assert.Equal(0, timing.Lines[5].Words);
        AssertNoWrongTiming(song, timing);
    }

    /// <summary>
    /// The regression gate: across many generated songs with every kind of disagreement at once (an offset, a
    /// dropped verse, an added break, a verse sung with other words, a repeated chorus, transcription noise), no
    /// timed line may be somewhere it is not sung. Coverage is allowed to fall; precision is not.
    /// </summary>
    [Fact]
    public void Time_AcrossGeneratedSongs_NeverTimesALineWrong()
    {
        var timedTotal = 0;
        var sungTotal = 0;
        for (var seed = 0; seed < 300; seed++)
        {
            var song = Generate(new Random(seed));
            var timing = LyricsLineTimer.Time(song.Lrc, song.Words);
            AssertNoWrongTiming(song, timing);
            timedTotal += timing.TimedCount;
            sungTotal += song.TrueStart.Count(t => t is not null);
        }
        // Not the point of the gate, but a timer that times nothing would pass it: keep coverage honest.
        Assert.True(timedTotal > sungTotal / 2, $"timed {timedTotal} of {sungTotal} sung lines");
    }

    private static Song Generate(Random rng)
    {
        var lineCount = rng.Next(16, 40);
        var verses = DistinctLines(lineCount, seed: rng.Next(), wordsPerLine: rng.Next(3, 8)).ToList();
        var chorus = DistinctLines(3, seed: rng.Next(), wordsPerLine: 4);
        // Drop a chorus in after every few verse lines.
        var texts = new List<string>();
        for (var i = 0; i < verses.Count; i++)
        {
            texts.Add(verses[i]);
            if (i % 8 == 7)
                texts.AddRange(chorus);
        }

        var lrcAt = new double[texts.Count];
        var t = rng.NextDouble() * 20;
        for (var i = 0; i < texts.Count; i++)
        {
            lrcAt[i] = t;
            t += 3 + (rng.NextDouble() * 3);
        }

        // The recording: a constant offset, then a dropped run of lines or an added break somewhere.
        var sungAt = new double?[texts.Count];
        var offset = (rng.NextDouble() * 30) - 15;
        var dropFrom = rng.Next(3) == 0 ? rng.Next(texts.Count) : -1;
        var dropLen = rng.Next(2, 6);
        var breakAt = rng.Next(3) == 0 ? rng.Next(texts.Count) : -1;
        var breakLen = 5 + (rng.NextDouble() * 20);
        var replaceFrom = rng.Next(4) == 0 ? rng.Next(texts.Count) : -1;
        var replaced = new List<(double, string)>();
        var shift = 0.0;
        for (var i = 0; i < texts.Count; i++)
        {
            if (i == breakAt)
                shift += breakLen;
            if (dropFrom >= 0 && i >= dropFrom && i < dropFrom + dropLen)
            {
                // The LRC's lines here are not in the recording; what follows comes that much earlier.
                shift -= (i + 1 < texts.Count ? lrcAt[i + 1] : lrcAt[i] + 4) - lrcAt[i];
                continue;
            }
            var at = lrcAt[i] + offset + shift;
            if (at < 0)
                continue;
            if (replaceFrom >= 0 && i >= replaceFrom && i < replaceFrom + 4)
            {
                replaced.Add((at, string.Join(' ', Enumerable.Range(0, 5).Select(_ => "la"))));
                continue;
            }
            sungAt[i] = at;
        }

        var song = Build(texts, lrcAt, sungAt, replaced);
        return song with { Words = Noisy(song.Words, rng) };
    }

    /// <summary>What a transcript does to the words: drops some, misspells some, hears a few that were not sung.</summary>
    private static List<TimedWord> Noisy(List<TimedWord> words, Random rng)
    {
        var result = new List<TimedWord>();
        foreach (var w in words)
        {
            var roll = rng.NextDouble();
            if (roll < 0.08)
                continue;
            if (roll < 0.16 && w.Word.Length > 4)
                result.Add(w with { Word = w.Word[..^1] });
            else
                result.Add(w);
            if (rng.NextDouble() < 0.05)
                result.Add(new TimedWord("yeah", w.Start + 0.1, w.Start + 0.2));
        }
        return result;
    }

    [Fact]
    public void With_fallback_keeps_heard_times_and_takes_the_aligners_time_for_the_rest()
    {
        TimedLyricLine L(string text, double provider, double? heard) => new(text, provider, heard, 0, 0, 1);
        var lrc = LyricsLineTimer.FormatWithFallback(
            [
                L("intro", 1.0, null),       // the aligner's 2.0
                L("one", 5.0, 7.0),
                L("two", 10.0, null),        // the aligner's 11.0
                L("three", 15.0, 14.0),
                L("four", 20.0, null),       // the aligner's 25.0 is past "five": held at 21.5
                L("five", 30.0, 21.5),
                L("extra", 33.0, null),      // the aligner lacks it: the offset before it (-8.5)
            ],
            LyricsTimingValidator.ParseLrc(
                "[00:02.00]Intro\n[00:06.00]one\n[00:11.00]two!\n[00:13.00]three\n[00:25.00]four\n[00:26.00]five"));

        Assert.Equal(
            "[00:02.00]intro\n[00:07.00]one\n[00:11.00]two\n[00:14.00]three\n[00:21.50]four\n[00:21.50]five\n[00:24.50]extra",
            lrc);
    }

    [Fact]
    public void With_fallback_pairs_a_repeated_line_with_its_own_repetition()
    {
        TimedLyricLine L(string text, double provider) => new(text, provider, null, 0, 0, 1);
        var lrc = LyricsLineTimer.FormatWithFallback(
            [L("hook", 1.0), L("verse", 5.0), L("hook", 9.0), L("bridge", 12.0), L("hook", 15.0)],
            // The aligner's LRC without the bridge: the third hook is still the third.
            LyricsTimingValidator.ParseLrc("[00:03.00]hook\n[00:07.00]verse\n[00:11.00]hook\n[00:20.00]hook"));

        Assert.Equal("[00:03.00]hook\n[00:07.00]verse\n[00:11.00]hook\n[00:14.00]bridge\n[00:20.00]hook", lrc);
    }
}
