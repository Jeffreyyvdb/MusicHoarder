using System.Globalization;
using System.Text;

namespace MusicHoarder.Api.Enrichment;

/// <summary>What the line timer concluded about a synced LRC once it had heard the song.</summary>
public enum LineTimingVerdict
{
    /// <summary>The heard lines agree with the LRC's own timestamps: nothing to fix.</summary>
    Confirmed,

    /// <summary>
    /// At least one section of the song was heard well enough to time, and the heard lines there are timed from
    /// the audio. Lines that were not heard carry no time at all.
    /// </summary>
    Retimed,

    /// <summary>Too few lines were heard to say anything; the LRC is left as it is.</summary>
    Insufficient,
}

/// <summary>One line of the official LRC, with the time it was heard at when the audio proved it.</summary>
/// <param name="Text">The line's text, verbatim from the LRC.</param>
/// <param name="ProviderStart">The LRC's own timestamp, in seconds.</param>
/// <param name="HeardStart">
/// When the line starts in the audio, in seconds, or null when the transcript did not prove it. Never filled in
/// from the neighbours or from the LRC: an untimed line is shown untimed.
/// </param>
/// <param name="Matched">How many of the line's words the transcript heard (0 when untimed).</param>
/// <param name="Exact">How many of those were heard exactly rather than as a near spelling.</param>
/// <param name="Words">How many words the line has.</param>
public sealed record TimedLyricLine(
    string Text, double ProviderStart, double? HeardStart, int Matched, int Exact, int Words);

/// <summary>The line timer's result for a whole LRC.</summary>
/// <param name="Verdict">What the heard lines say about the LRC.</param>
/// <param name="Lines">One entry per parsed LRC line, in <see cref="LyricsTimingValidator.ParseLrc"/>'s order.</param>
public sealed record LyricsLineTiming(LineTimingVerdict Verdict, IReadOnlyList<TimedLyricLine> Lines)
{
    /// <summary>How many lines carry a heard time.</summary>
    public int TimedCount => Lines.Count(l => l.HeardStart is not null);
}

/// <summary>
/// Times the lines of an official synced LRC from a word-level transcript, precision first: a line gets a time
/// only when its own words were heard together, in order with the lines around it, inside a stretch of the song
/// whose heard lines agree on one offset from the LRC. Every other line stays untimed rather than guessed.
///
/// <para>
/// Measured offline on 85 library songs (prompted whisper-large-v3 on the full mix, the transcript production
/// gets): of the lines a second model could check, 91% of the timed lines started within 1 s of where two other
/// models heard them, and no timed line was contradicted by them. Filling the unheard lines from the LRC's
/// timestamps, or interpolating between heard ones, is what <see cref="ForcedLyricsAligner"/> does for the
/// transcription and it was wrong for 18-51% of such lines; that is why this type never fills them in.
/// </para>
///
/// <para>Pure and deterministic: no clock, no I/O.</para>
/// </summary>
public static class LyricsLineTimer
{
    // Needleman–Wunsch scores: an exact word, a near spelling ("gonna"/"gona", "runnin"/"running"), anything else.
    private const int Exact = 2;
    private const int Near = 1;
    private const int Mismatch = -1;
    private const int Gap = -1;

    // The DP matrix is lines' words × heard words; a song never comes near this, but a pathological input must
    // not allocate gigabytes.
    private const long MaxCells = 8_000_000;

    // A heard line: at least half its words (all of them for a one- or two-word line), at least two heard
    // exactly (all of them for a short line), sung within 1 s + 0.45 s per word, with few stray heard words in
    // between. Its start is its first heard word, moved back 0.3 s per word that was missed before it.
    private const double MinMatchedFraction = 0.5;
    private const double SpanBase = 1.0;
    private const double SpanPerWord = 0.45;
    private const double StrayBase = 2.0;
    private const double StrayPerWord = 0.5;
    private const double LeadPerMissedWord = 0.3;

    // Sections: a piecewise-constant offset from the LRC fitted over the heard lines. A heard line further than
    // OutlierCost from its section's offset costs as much as an outlier; a new section costs SectionCost. A
    // section is trusted only with MinInliers heard lines within InlierTolerance of its offset, on at least
    // MinDistinctTexts different lines (a chorus heard three times is not three independent witnesses).
    private const double OutlierCost = 1.5;
    private const double SectionCost = 4.0;
    private const double InlierTolerance = 0.75;
    private const int MinInliers = 3;
    private const int MinDistinctTexts = 2;
    private const int MaxSectionLength = 200;

    // Confirmed: enough heard lines, nearly all of them where the LRC already put them.
    private const int ConfirmMinHeard = 8;
    private const double ConfirmTolerance = 1.0;
    private const double ConfirmFraction = 0.9;

    /// <param name="lines">The official LRC, parsed with <see cref="LyricsTimingValidator.ParseLrc"/>.</param>
    /// <param name="words">The transcript's words with their start times.</param>
    /// <param name="durationSeconds">The track's length, when known: no line is timed past it.</param>
    public static LyricsLineTiming Time(
        IReadOnlyList<LrcLine> lines, IReadOnlyList<TimedWord> words, double? durationSeconds = null)
    {
        var lineTokens = lines.Select(l => Tokenize(l.Text)).ToArray();
        var heardWords = words
            .Select(w => (Norm: Normalize(w.Word), w.Start))
            .Where(w => w.Norm.Length > 0)
            .ToArray();

        var chain = Monotone(Anchors(lineTokens, heardWords));
        var heard = new HeardLine?[lines.Count];
        foreach (var section in Sections(lines, chain))
        {
            var good = section.Where(a => a.Inlier).Select(a => a.Anchor).ToList();
            if (good.Count < MinInliers)
                continue;
            // Compared as the aligner sees them, so "oh yeah" and "Oh, yeah!" are one witness, not two.
            var distinct = good.Select(a => string.Join(' ', lineTokens[a.Line])).Distinct().Count();
            if (distinct < MinDistinctTexts)
                continue;
            foreach (var a in good)
            {
                if (a.Start >= 0 && (durationSeconds is not { } d || a.Start <= d))
                    heard[a.Line] = a;
            }
        }

        var timed = new List<TimedLyricLine>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var a = heard[i];
            timed.Add(new TimedLyricLine(
                lines[i].Text,
                lines[i].Start,
                a?.Start is { } s ? Math.Round(s, 3) : null,
                a?.Matched ?? 0,
                a?.Exact ?? 0,
                lineTokens[i].Length));
        }

        return new LyricsLineTiming(Verdict(lines, chain, heard), timed);
    }

    private static LineTimingVerdict Verdict(IReadOnlyList<LrcLine> lines, List<HeardLine> chain, HeardLine?[] heard)
    {
        if (chain.Count >= ConfirmMinHeard)
        {
            var agree = chain.Count(a => Math.Abs(a.Start - lines[a.Line].Start) <= ConfirmTolerance);
            if (agree >= ConfirmFraction * chain.Count)
                return LineTimingVerdict.Confirmed;
        }
        return heard.Any(h => h is not null) ? LineTimingVerdict.Retimed : LineTimingVerdict.Insufficient;
    }

    private sealed record HeardLine(int Line, double Start, int Matched, int Exact);

    /// <summary>Lines whose words were heard together, with the time the line starts at.</summary>
    private static List<HeardLine> Anchors(string[][] lineTokens, (string Norm, double Start)[] heardWords)
    {
        var refTokens = new List<(int Line, int Index, string Norm)>();
        for (var li = 0; li < lineTokens.Length; li++)
            for (var k = 0; k < lineTokens[li].Length; k++)
                refTokens.Add((li, k, lineTokens[li][k]));

        var result = new List<HeardLine>();
        if (refTokens.Count == 0 || heardWords.Length == 0
            || (long)refTokens.Count * heardWords.Length > MaxCells)
            return result;

        var aligned = Align(refTokens.Select(t => t.Norm).ToArray(), heardWords.Select(w => w.Norm).ToArray());

        // Per line, its matched words: (index in the line, heard word, score), in order.
        var perLine = new Dictionary<int, List<(int Index, int Heard, int Score)>>();
        for (var r = 0; r < refTokens.Count; r++)
        {
            var (j, score) = aligned[r];
            if (j < 0 || score <= 0)
                continue;
            if (!perLine.TryGetValue(refTokens[r].Line, out var list))
                perLine[refTokens[r].Line] = list = [];
            list.Add((refTokens[r].Index, j, score));
        }

        foreach (var (li, matches) in perLine)
        {
            var n = lineTokens[li].Length;
            var need = n <= 2 ? n : Math.Max(2, (int)Math.Ceiling(MinMatchedFraction * n));
            if (matches.Count < need)
                continue;
            var exact = matches.Count(m => m.Score == Exact);
            if (exact < (n <= 2 ? n : 2))
                continue;
            var times = matches.Select(m => heardWords[m.Heard].Start).ToList();
            if (times.Max() - times.Min() > SpanBase + (SpanPerWord * n))
                continue;
            var stray = matches[^1].Heard - matches[0].Heard + 1 - matches.Count;
            if (stray > StrayBase + (StrayPerWord * n))
                continue;
            var first = matches[0];
            result.Add(new HeardLine(li, heardWords[first.Heard].Start - (LeadPerMissedWord * first.Index), matches.Count, exact));
        }

        result.Sort((a, b) => a.Line.CompareTo(b.Line));
        return result;
    }

    /// <summary>The longest run of heard lines that increases in both line order and time.</summary>
    private static List<HeardLine> Monotone(List<HeardLine> anchors)
    {
        if (anchors.Count == 0)
            return anchors;
        var best = new int[anchors.Count];
        var prev = new int[anchors.Count];
        for (var i = 0; i < anchors.Count; i++)
        {
            best[i] = 1;
            prev[i] = -1;
            for (var j = 0; j < i; j++)
            {
                if (anchors[j].Line < anchors[i].Line && anchors[j].Start < anchors[i].Start && best[j] + 1 > best[i])
                {
                    best[i] = best[j] + 1;
                    prev[i] = j;
                }
            }
        }

        var end = 0;
        for (var i = 1; i < best.Length; i++)
            if (best[i] > best[end])
                end = i;
        var chain = new List<HeardLine>();
        for (var i = end; i >= 0; i = prev[i])
            chain.Add(anchors[i]);
        chain.Reverse();
        return chain;
    }

    /// <summary>
    /// Splits the chain into sections that each keep one offset from the LRC (a verse the LRC has and the
    /// recording drops shifts everything after it), by dynamic programming over section boundaries.
    /// </summary>
    private static List<List<(HeardLine Anchor, bool Inlier)>> Sections(IReadOnlyList<LrcLine> lines, List<HeardLine> chain)
    {
        var n = chain.Count;
        var sections = new List<List<(HeardLine, bool)>>();
        if (n == 0)
            return sections;
        var offset = chain.Select(a => a.Start - lines[a.Line].Start).ToArray();

        var cache = new Dictionary<(int, int), (double Cost, double Center, bool[] Inliers)>();
        (double Cost, double Center, bool[] Inliers) Fit(int p, int q)
        {
            if (cache.TryGetValue((p, q), out var hit))
                return hit;
            var x = offset[p..q];
            var center = Median(x);
            var cost = 0d;
            var inliers = new bool[x.Length];
            var inlierCount = 0;
            for (var k = 0; k < x.Length; k++)
            {
                var r = Math.Abs(x[k] - center);
                cost += Math.Min(r, OutlierCost);
                inliers[k] = r < Math.Min(OutlierCost, InlierTolerance);
                if (inliers[k])
                    inlierCount++;
            }
            if (inlierCount < MinInliers)
                cost += (OutlierCost * (MinInliers - inlierCount)) + 2.0;
            return cache[(p, q)] = (cost, center, inliers);
        }

        var total = new double[n + 1];
        var back = new int[n + 1];
        Array.Fill(total, double.PositiveInfinity);
        total[0] = 0;
        for (var q = 1; q <= n; q++)
        {
            for (var p = Math.Max(0, q - MaxSectionLength); p < q; p++)
            {
                var v = total[p] + Fit(p, q).Cost + SectionCost;
                if (v < total[q])
                {
                    total[q] = v;
                    back[q] = p;
                }
            }
        }

        for (var q = n; q > 0; q = back[q])
        {
            var p = back[q];
            var inliers = Fit(p, q).Inliers;
            sections.Add(Enumerable.Range(p, q - p).Select(k => (chain[k], inliers[k - p])).ToList());
        }
        sections.Reverse();
        return sections;
    }

    private static double Median(double[] values)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    /// <summary>Global alignment of the LRC's words to the heard words: per LRC word, (heard index or -1, score).</summary>
    private static (int Heard, int Score)[] Align(string[] reference, string[] hyp)
    {
        var n = reference.Length;
        var m = hyp.Length;
        var pairCache = new Dictionary<(string, string), int>();
        int S(int i, int j)
        {
            var key = (reference[i], hyp[j]);
            if (!pairCache.TryGetValue(key, out var s))
                pairCache[key] = s = Similarity(reference[i], hyp[j]);
            return s;
        }

        var f = new int[n + 1, m + 1];
        for (var i = 1; i <= n; i++)
            f[i, 0] = i * Gap;
        for (var j = 1; j <= m; j++)
            f[0, j] = j * Gap;
        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var d = f[i - 1, j - 1] + S(i - 1, j - 1);
                var u = f[i - 1, j] + Gap;
                var l = f[i, j - 1] + Gap;
                f[i, j] = Math.Max(d, Math.Max(u, l));
            }
        }

        var result = new (int, int)[n];
        Array.Fill(result, (-1, Mismatch));
        int a = n, b = m;
        while (a > 0 && b > 0)
        {
            var s = S(a - 1, b - 1);
            if (f[a, b] == f[a - 1, b - 1] + s)
            {
                result[a - 1] = (b - 1, s);
                a--;
                b--;
            }
            else if (f[a, b] == f[a - 1, b] + Gap)
            {
                a--;
            }
            else
            {
                b--;
            }
        }
        return result;
    }

    /// <summary>2 for the same word, 1 for a near spelling of a word of three letters or more, else -1.</summary>
    internal static int Similarity(string a, string b)
    {
        if (a == b)
            return Exact;
        if (a.Length >= 3 && b.Length >= 3)
        {
            var longer = Math.Max(a.Length, b.Length);
            if (1.0 - ((double)Levenshtein(a, b) / longer) >= 0.75)
                return Near;
            if ((a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))
                && Math.Min(a.Length, b.Length) >= 4)
                return Near;
        }
        return Mismatch;
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private static readonly char[] TokenSeparators = [' ', '\t', '\r', '\n', '-', '–', '—', '/'];

    /// <summary>A lyric line's comparable words: split on spaces, hyphens, dashes and slashes, then normalized.</summary>
    internal static string[] Tokenize(string text)
        => text.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(t => t.Length > 0)
            .ToArray();

    /// <summary>Lower-case letters and digits only, with accents folded off ("Café" and "cafe" compare equal).</summary>
    internal static string Normalize(string word)
    {
        var decomposed = word.ToLowerInvariant().Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The LRC to show for a retimed song: each heard line tagged with its heard time, each other line written
    /// without a tag, in the LRC's order. An ordinary LRC reader skips the untagged lines, so it only ever shows
    /// heard lines at heard times; the app's own viewer shows them untimed between their neighbours.
    /// </summary>
    public static string FormatPartialLrc(IEnumerable<TimedLyricLine> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.HeardStart is { } t)
                AppendTimed(sb, t, line.Text);
            else if (!string.IsNullOrWhiteSpace(line.Text))
                sb.Append(line.Text).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// The LRC players and file tags get for a retimed song, where a line without a time would be dropped: each
    /// heard line at its heard time, each other line at the time <paramref name="fallback"/> (the aligner's LRC,
    /// which times every line by interpolating between the words it matched) gives it, held between its heard
    /// neighbours so the order never changes. A line the fallback lacks keeps the offset of the line before it.
    ///
    /// <para>
    /// Measured offline on 85 library songs: with this for retimed songs, 773 lines players show were contradicted
    /// by two other models, against 796 with the aligner's LRC alone. Moving the unheard lines by their heard
    /// neighbours' offset instead was worse than either, so they keep the aligner's estimate. Only
    /// <see cref="FormatPartialLrc"/> is precise (no line contradicted); this is for readers that need every line.
    /// </para>
    /// </summary>
    public static string FormatWithFallback(IReadOnlyList<TimedLyricLine> lines, IReadOnlyList<LrcLine> fallback)
    {
        var fallbackStart = MatchInOrder(lines, fallback);
        var nextHeard = new double[lines.Count];
        var next = double.PositiveInfinity;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            nextHeard[i] = next;
            if (lines[i].HeardStart is { } h)
                next = h;
        }

        var sb = new StringBuilder();
        var previous = 0.0;
        var offset = 0.0;
        for (var i = 0; i < lines.Count; i++)
        {
            var t = lines[i].HeardStart
                ?? Math.Min(Math.Max(fallbackStart[i] ?? lines[i].ProviderStart + offset, previous), nextHeard[i]);
            offset = t - lines[i].ProviderStart;
            AppendTimed(sb, t, lines[i].Text);
            previous = t;
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// For each line, the start of the fallback line with the same words in a longest common subsequence of the
    /// two, so a repeated chorus line pairs with its own repetition and a line only one side has pairs with none.
    /// </summary>
    private static double?[] MatchInOrder(IReadOnlyList<TimedLyricLine> lines, IReadOnlyList<LrcLine> fallback)
    {
        var a = lines.Select(l => string.Join(' ', Tokenize(l.Text))).ToArray();
        var b = fallback.Select(l => string.Join(' ', Tokenize(l.Text))).ToArray();
        if ((long)a.Length * b.Length > MaxCells)
            return new double?[a.Length];
        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
            {
                lcs[i, j] = a[i].Length > 0 && a[i] == b[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var starts = new double?[a.Length];
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            if (a[i].Length > 0 && a[i] == b[j])
                starts[i++] = fallback[j++].Start;
            else if (lcs[i + 1, j] >= lcs[i, j + 1])
                i++;
            else
                j++;
        }
        return starts;
    }

    private static void AppendTimed(StringBuilder sb, double seconds, string text)
    {
        var cs = (long)Math.Round(seconds * 100, MidpointRounding.AwayFromZero);
        sb.Append('[')
            .Append((cs / 6000).ToString("00", CultureInfo.InvariantCulture)).Append(':')
            .Append((cs / 100 % 60).ToString("00", CultureInfo.InvariantCulture)).Append('.')
            .Append((cs % 100).ToString("00", CultureInfo.InvariantCulture)).Append(']')
            .Append(text).Append('\n');
    }
}
