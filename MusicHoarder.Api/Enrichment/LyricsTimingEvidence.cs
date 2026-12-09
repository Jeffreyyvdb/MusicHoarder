using System.Text;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// How well one timing hypothesis (the LRC moved by some shift) agrees with the words heard in one window,
/// judged line by line where the hypothesis puts each line.
/// </summary>
/// <param name="Judged">Lines the hypothesis puts inside the window with at least two words to look for.</param>
/// <param name="Supported">Lines heard where the hypothesis puts them: starting within tolerance, most words following.</param>
/// <param name="Distinct">
/// The supported lines whose words no other line of the lyric repeats. Only these say WHERE in the song the
/// window is: a refrain line heard in place fits every repeat of the refrain equally well.
/// </param>
/// <param name="Contradicted">
/// Lines whose own slot (from their start to the next line's) holds other words but hardly any of theirs: the
/// audio sings something else at that moment. A line where nothing was heard is neither, because a thin
/// transcript is not evidence against it, and words spilling in from beyond the slot never count against it.
/// </param>
/// <param name="Displaced">
/// Lines heard in the window, opening words and most of the rest, but starting further than tolerance from where
/// the hypothesis puts them: positive evidence that this line, at least, is not where the timing says.
/// </param>
/// <param name="Spread">
/// Mean absolute deviation of the supported lines' start errors from their median, in seconds. A mean, not a
/// median: lines at +1.4s, −1.4s, +1.4s, −1.4s, +1.4s are each inside tolerance, and the median deviation of
/// the majority would call them perfectly agreed.
/// </param>
internal readonly record struct HypothesisFit(int Judged, int Supported, int Distinct, int Contradicted, int Displaced, double Spread)
{
    /// <summary>Lines the window's words speak against: sung over by other words, or heard elsewhere.</summary>
    public int Against => Contradicted + Displaced;

    /// <summary>
    /// The hypothesis is positively confirmed: at least three lines heard in place, two of them lines the
    /// lyric does not repeat, at least half the judged lines among them, three in place for every line the
    /// words speak against, and the lines in place agreeing with each other to within half the tolerance.
    /// </summary>
    public bool Confirms(LyricsTimingOptions opts)
        => Supported >= 3
           && Distinct >= 2
           && Supported * 2 >= Judged
           && Supported >= 3 * Against
           && Spread <= opts.OkToleranceSeconds / 2;

    /// <summary>
    /// True when the words speak against more than a quarter as many lines as they place: the timing is not
    /// merely unconfirmed, some of it is heard to be wrong.
    /// </summary>
    public bool Objects => Supported < 3 * Against;

    /// <summary>
    /// The hypothesis is positively rejected: at least three lines contradicted by what was sung in their own
    /// slot, and no more than one in three of those heard in place. Lines merely missing from the transcript
    /// never count, so a thin transcript can not reject anything.
    /// </summary>
    public bool Rejects()
        => Contradicted >= 3 && Supported * 3 <= Contradicted;
}

/// <summary>Where a window's words sit in the lyric text, from <see cref="LyricsTimingEvidence.Locate"/>.</summary>
/// <param name="Offset">Median of (heard time − LRC-implied time) over the matched words.</param>
/// <param name="Spread">Median absolute deviation of those errors.</param>
/// <param name="Matched">How many words matched.</param>
/// <param name="Confidence">Share of the heard words that matched, 0-1.</param>
/// <param name="Ambiguous">
/// True when another stretch of the lyric matches the window almost as well at a different offset — what a
/// repeated chorus does. Such an offset is never trusted.
/// </param>
internal readonly record struct Location(double Offset, double Spread, int Matched, double Confidence, bool Ambiguous);

/// <summary>
/// The evidence the timing probe reasons from. Pure functions over an LRC and the timed words of one window,
/// kept apart from the probe so the probe reads as the decision it makes and this as the measuring it does.
/// </summary>
internal static class LyricsTimingEvidence
{
    /// <summary>A rival alignment scoring at least this share of the best one makes the best one ambiguous.</summary>
    private const double RivalScoreShare = 0.8;

    /// <summary>A line counts as heard in place when this share of its words is heard there.</summary>
    private const double HeardShare = 0.6;

    /// <summary>A line counts as contradicted when at most this share of its words is heard where it should be…</summary>
    private const double MissingShare = 0.2;

    /// <summary>…and at least this many other words are heard there instead.</summary>
    private const int OtherWordsHeard = 3;

    /// <summary>The longest a line's slot runs when the next line is far off (an instrumental after it).</summary>
    private const double MaxSlotSeconds = 8;

    /// <summary>
    /// The LRC's lines with text. Blank timestamp lines (screen clears, end markers) carry no words to hear,
    /// so nothing about timing is judged from them.
    /// </summary>
    public static List<LrcLine> SungLines(IEnumerable<LrcLine> lines)
        => lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).ToList();

    /// <summary>
    /// Step 1 of the probe: forced-aligns the lines the LRC claims start inside the window against its words.
    /// Confirmed only when most of the lines that anchored (more than half) sit within tolerance of where the
    /// LRC puts them; a median alone would pass lines scattered seconds either side of their stamps. Returns
    /// the median error and the share of the claimed words that matched.
    /// </summary>
    public static (double Error, double MatchRatio)? ConfirmByAlignment(
        IReadOnlyList<LrcLine> sung, IReadOnlyList<TimedWord> words, double start, double end, LyricsTimingOptions opts)
    {
        var claimed = sung.Where(l => l.Start >= start && l.Start < end).ToList();
        if (claimed.Count < 2)
            return null;

        // The alignment only asks how much of the claimed text was heard, never how much of what was heard
        // is the claimed text: two lines on time amid thirty words of something else would align perfectly.
        // So most of the window's words must be this part of the lyric (or the tail of the line before it).
        var expected = sung.Where(l => l.Start >= start - MaxSlotSeconds && l.Start < end).SelectMany(l => Tokens(l.Text)).ToList();
        var heard = words.Select(w => Normalize(w.Word)).Where(n => n.Length > 0).Select((n, h) => (h, n)).ToList();
        if (heard.Count == 0 || (double)Matches(expected, heard).Count / heard.Count < opts.MinCorrectionConfidence)
            return null;

        var alignment = ForcedLyricsAligner.AlignDetailed(claimed.Select(l => l.Text).ToList(), words, minMatchRatio: 0.35);
        if (alignment is null)
            return null;

        var errors = new List<double>();
        for (var i = 0; i < claimed.Count; i++)
            if (alignment.AnchoredStarts[i] is double actual)
                errors.Add(actual - claimed[i].Start);

        var onTime = errors.Count(e => Math.Abs(e) <= opts.OkToleranceSeconds);
        if (errors.Count < 2 || onTime * 2 <= errors.Count)
            return null;

        return (Median(errors), alignment.MatchRatio);
    }

    /// <summary>
    /// Judges the hypothesis "every line sits <paramref name="shift"/> seconds from its stamp" against one
    /// window, line by line and locally in time: for each line the hypothesis puts in the window, are its
    /// words heard right there? Unlike an alignment, this cannot be fooled into matching a line to the same
    /// words sung somewhere else, which is exactly how a repeated chorus aliases.
    /// </summary>
    public static HypothesisFit Fit(
        IReadOnlyList<LrcLine> sung, IReadOnlyList<TimedWord> words, double start, double end, double shift, LyricsTimingOptions opts)
    {
        var tolerance = opts.OkToleranceSeconds;
        var heard = words.Select(w => (Norm: Normalize(w.Word), w.Start)).Where(w => w.Norm.Length > 0).ToList();
        var lines = LinesInWindow(sung, start, end, shift).ToList();
        var repeated = RepeatedLines(sung);

        // First the lines heard in place, in order. Their words are then spent: a word one line accounts for
        // (the last word of a line, say, that the next line also opens with) never also places another line,
        // speaks against it, or hides where it really was heard.
        var spent = new bool[heard.Count];
        var inPlace = new bool[lines.Count];
        int supported = 0, distinct = 0;
        var errors = new List<double>();
        for (var k = 0; k < lines.Count; k++)
        {
            var (index, at, until, tokens) = lines[k];
            var near = Enumerable.Range(0, heard.Count)
                .Where(h => !spent[h] && heard[h].Start >= at - tolerance && heard[h].Start <= Math.Min(until + tolerance, end))
                .ToList();
            var matched = Matches(tokens, near.Select(h => (h, heard[h].Norm)));

            // Heard in place means the line STARTS where the hypothesis says: one of its first two words is
            // heard within tolerance of that moment, and most of its words follow. Without the start, a long
            // line sung a few seconds earlier would spill its later words into the interval and half-support
            // a timing that is wrong.
            var anchor = Opening(tokens, heard, near).FirstOrDefault(h => Math.Abs(heard[h].Start - at) <= tolerance, -1);
            if (anchor < 0 || matched.Count < Needed(tokens))
                continue;

            inPlace[k] = true;
            supported++;
            if (!repeated[index])
                distinct++;
            errors.Add(heard[anchor].Start - at);
            foreach (var h in matched)
                spent[h] = true;
        }

        int contradicted = 0, displaced = 0;
        var unspent = Enumerable.Range(0, heard.Count).Where(h => !spent[h]).ToList();
        for (var k = 0; k < lines.Count; k++)
        {
            if (inPlace[k])
                continue;

            var (_, at, until, tokens) = lines[k];
            var slot = unspent.Where(h => heard[h].Start >= at && heard[h].Start < until).ToList();
            var ownWords = Matches(tokens, slot.Select(h => (h, heard[h].Norm))).Count;
            if (ownWords <= Math.Floor(MissingShare * tokens.Count) && slot.Count - ownWords >= OtherWordsHeard)
            {
                contradicted++;
                continue;
            }

            var openings = Opening(tokens, heard, unspent).ToList();
            if (openings.Count > 0
                && openings.All(h => Math.Abs(heard[h].Start - at) > tolerance)
                && Matches(tokens, unspent.Select(h => (h, heard[h].Norm))).Count >= Needed(tokens))
            {
                displaced++;
            }
        }

        var median = Median(errors);
        var spread = errors.Count == 0 ? 0 : errors.Average(e => Math.Abs(e - median));
        return new HypothesisFit(lines.Count, supported, distinct, contradicted, displaced, spread);
    }

    /// <summary>How many of a line's words make it heard: most of them, and never fewer than two.</summary>
    private static int Needed(List<string> tokens) => (int)Math.Max(2, Math.Ceiling(HeardShare * tokens.Count));

    /// <summary>The heard words among <paramref name="candidates"/> that are one of the line's first two words.</summary>
    private static IEnumerable<int> Opening(List<string> tokens, List<(string Norm, double Start)> heard, IEnumerable<int> candidates)
    {
        var opening = tokens.Take(2).ToHashSet();
        return candidates.Where(h => opening.Contains(heard[h].Norm));
    }

    /// <summary>Which of the heard words are the line's own, each of its words used at most as often as the line has it.</summary>
    private static List<int> Matches(List<string> tokens, IEnumerable<(int Index, string Norm)> candidates)
    {
        var wanted = tokens.GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
        var matched = new List<int>();
        foreach (var (index, norm) in candidates)
        {
            if (wanted.TryGetValue(norm, out var left) && left > 0)
            {
                wanted[norm] = left - 1;
                matched.Add(index);
            }
        }
        return matched;
    }

    /// <summary>
    /// Per sung line: does another line hold most of its words (a refrain sung again, with or without a
    /// lead-in)? Hearing such a line says the window is at one of the repeats, not which.
    /// </summary>
    public static bool[] RepeatedLines(IReadOnlyList<LrcLine> sung)
    {
        var bags = sung.Select(l => Tokens(l.Text).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count())).ToList();
        var repeated = new bool[sung.Count];
        for (var i = 0; i < sung.Count; i++)
        {
            var size = bags[i].Values.Sum();
            if (size == 0)
                continue;
            for (var j = 0; j < sung.Count && !repeated[i]; j++)
            {
                if (j == i)
                    continue;
                var shared = bags[i].Sum(kv => Math.Min(kv.Value, bags[j].GetValueOrDefault(kv.Key)));
                repeated[i] = shared >= HeardShare * size;
            }
        }
        return repeated;
    }

    /// <summary>How many lines <see cref="Fit"/> would judge in a window, so a window that cannot decide anything is never paid for.</summary>
    public static int JudgeableLines(IReadOnlyList<LrcLine> sung, double start, double end, double shift)
        => LinesInWindow(sung, start, end, shift).Count();

    /// <summary>
    /// How many of those lines the lyric does not repeat. <see cref="HypothesisFit.Confirms"/> needs two of
    /// them heard in place, so a window with fewer can never confirm a timing and is not worth paying for.
    /// </summary>
    public static int DistinctLines(IReadOnlyList<LrcLine> sung, bool[] repeated, double start, double end, double shift)
        => LinesInWindow(sung, start, end, shift).Count(l => !repeated[l.Index]);

    /// <summary>
    /// The lines a hypothesis puts inside a window: which sung line it is, where it starts, where its slot ends
    /// (the next line's start, capped at <see cref="MaxSlotSeconds"/> and at the window's end), and its words. One-word lines
    /// ("Yeah") are skipped: a single common word heard nearby proves nothing.
    /// </summary>
    private static IEnumerable<(int Index, double At, double Until, List<string> Tokens)> LinesInWindow(
        IReadOnlyList<LrcLine> sung, double start, double end, double shift)
    {
        for (var i = 0; i < sung.Count; i++)
        {
            var at = sung[i].Start + shift;
            // Leave a second for the line to be sung before the window closes.
            if (at < start || at >= end - 1)
                continue;

            var tokens = Tokens(sung[i].Text);
            if (tokens.Count < 2)
                continue;

            // The slot ends where the next line starts, and is empty when that line shares this one's stamp
            // (a duet): the other voice's words must never be read as sung over this line.
            var next = i + 1 < sung.Count ? sung[i + 1].Start + shift : at + 6;
            yield return (i, at, Math.Min(Math.Min(Math.Max(next, at), at + MaxSlotSeconds), end), tokens);
        }
    }

    /// <summary>
    /// Step 2 of the probe: finds where the window's words sit in the whole lyric text (a Smith-Waterman local
    /// alignment) and how far that is from where the LRC puts them. Also looks for the best rival stretch: the
    /// lyric with the winning stretch blanked out, aligned again. A rival scoring nearly as well at another
    /// offset makes the answer <see cref="Location.Ambiguous"/>.
    /// </summary>
    public static Location? Locate(IReadOnlyList<LrcLine> sung, IReadOnlyList<TimedWord> words, LyricsTimingOptions opts)
    {
        // Reference tokens, each remembering the time the LRC implies for it. A line's words are spread evenly
        // between its own timestamp and the next line's, so a word matched late in a line is not read as
        // evidence that the whole line is late.
        var reference = new List<(string Norm, double ImpliedTime)>();
        for (var i = 0; i < sung.Count; i++)
        {
            var tokens = Tokens(sung[i].Text);
            if (tokens.Count == 0)
                continue;

            var lineStart = sung[i].Start;
            var lineEnd = i + 1 < sung.Count ? sung[i + 1].Start : lineStart + (tokens.Count * 0.4);
            var span = Math.Max(0.1, Math.Min(lineEnd - lineStart, tokens.Count * 0.6));

            for (var t = 0; t < tokens.Count; t++)
                reference.Add((tokens[t], lineStart + (span * t / tokens.Count)));
        }

        var hyp = words.Select(w => (Norm: Normalize(w.Word), w.Start)).Where(w => w.Norm.Length > 0).ToList();
        if (reference.Count == 0 || hyp.Count == 0)
            return null;

        var best = SmithWaterman(reference, hyp);
        if (best.Pairs.Count < opts.MinMatchedWords)
            return null;

        var (offset, spread) = OffsetOf(best.Pairs);

        var masked = reference.ToList();
        for (var i = best.RefFrom; i <= best.RefTo; i++)
            masked[i] = ("\0", masked[i].ImpliedTime);
        var rival = SmithWaterman(masked, hyp);
        var ambiguous = rival.Pairs.Count > 0
            && rival.Score >= RivalScoreShare * best.Score
            && Math.Abs(OffsetOf(rival.Pairs).Offset - offset) > opts.OkToleranceSeconds;

        return new Location(offset, spread, best.Pairs.Count, Math.Min(1.0, (double)best.Pairs.Count / hyp.Count), ambiguous);
    }

    private static (double Offset, double Spread) OffsetOf(List<(double Implied, double Actual)> pairs)
    {
        var errors = pairs.Select(p => p.Actual - p.Implied).ToList();
        var offset = Median(errors);
        return (offset, Median(errors.Select(e => Math.Abs(e - offset)).ToList()));
    }

    /// <summary>
    /// Smith-Waterman local alignment: the single best-matching stretch of the lyric text for the probed
    /// words. Returns the pairs that genuinely matched, the score, and the reference range the stretch
    /// covers. Local (not global) because the window is a few seconds of a whole song — almost all of the
    /// reference is irrelevant and must cost nothing to skip.
    /// </summary>
    private static (List<(double Implied, double Actual)> Pairs, int Score, int RefFrom, int RefTo) SmithWaterman(
        IReadOnlyList<(string Norm, double ImpliedTime)> reference,
        IReadOnlyList<(string Norm, double Start)> hypothesis)
    {
        const int match = 3, mismatch = -2, gap = -2;
        var n = reference.Count;
        var m = hypothesis.Count;

        var f = new int[n + 1, m + 1];
        var bestScore = 0;
        int bestI = 0, bestJ = 0;

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var diag = f[i - 1, j - 1] + (reference[i - 1].Norm == hypothesis[j - 1].Norm ? match : mismatch);
                var score = Math.Max(0, Math.Max(diag, Math.Max(f[i - 1, j] + gap, f[i, j - 1] + gap)));
                f[i, j] = score;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestI = i;
                    bestJ = j;
                }
            }
        }

        var pairs = new List<(double, double)>();
        var (ri, hj) = (bestI, bestJ);
        var refFrom = bestI - 1;
        while (ri > 0 && hj > 0 && f[ri, hj] > 0)
        {
            var same = reference[ri - 1].Norm == hypothesis[hj - 1].Norm;
            var diag = f[ri - 1, hj - 1] + (same ? match : mismatch);
            refFrom = ri - 1;
            if (f[ri, hj] == diag)
            {
                if (same)
                    pairs.Add((reference[ri - 1].ImpliedTime, hypothesis[hj - 1].Start));
                ri--;
                hj--;
            }
            else if (f[ri, hj] == f[ri - 1, hj] + gap)
            {
                ri--;
            }
            else
            {
                hj--;
            }
        }

        return (pairs, bestScore, Math.Max(0, refFrom), Math.Max(0, bestI - 1));
    }

    public static double Median(List<double> values)
    {
        if (values.Count == 0)
            return 0;
        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static List<string> Tokens(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).Where(t => t.Length > 0).ToList();

    private static string Normalize(string word)
    {
        var sb = new StringBuilder(word.Length);
        foreach (var c in word)
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
