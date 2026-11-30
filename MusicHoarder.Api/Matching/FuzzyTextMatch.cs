using System.Text.RegularExpressions;
using FuzzySharp;

namespace MusicHoarder.Api.Matching;

/// <summary>
/// Shared artist/title fuzzy comparison used by the name-based enrichment providers.
/// </summary>
public static partial class FuzzyTextMatch
{
    /// <summary>
    /// Fuzzy similarity (0..100) between two artist/title strings.
    /// <para>
    /// Both sides are first run through <see cref="TitleNormalizer.NormalizeForSearch"/>.
    /// When normalization reduces a <i>non-empty</i> raw value to empty — e.g. a symbol-only
    /// artist such as "¥$" whose characters are all stripped as punctuation — we fall back to a
    /// casefolded comparison of the raw text rather than treating the pair as a perfect match.
    /// That avoids the bug where a wrong candidate ("RAREKID") silently scored as a 100% artist
    /// agreement just because the source artist normalized away.
    /// </para>
    /// Returns <c>null</c> when one side has no comparable text at all (genuinely unknown), so
    /// callers can decide how to handle a missing signal instead of assuming agreement.
    /// </summary>
    public static double? Ratio(string? source, string? candidate)
    {
        var sourceNorm = TitleNormalizer.NormalizeForSearch(source);
        var candNorm = TitleNormalizer.NormalizeForSearch(candidate);
        return RatioPreNormalized(sourceNorm, candNorm, source, candidate);
    }

    /// <summary>
    /// Identical to <see cref="Ratio"/> when callers have already computed
    /// <see cref="TitleNormalizer.NormalizeForSearch"/> for both strings (e.g. inside O(n²) dedup loops).
    /// </summary>
    public static double? RatioPreNormalized(string sourceNorm, string candNorm, string? source, string? candidate)
    {
        if (sourceNorm.Length > 0 && candNorm.Length > 0)
            return Fuzz.WeightedRatio(sourceNorm, candNorm);

        var sourceRaw = source?.Trim().ToLowerInvariant();
        var candRaw = candidate?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(sourceRaw) && !string.IsNullOrEmpty(candRaw))
            return Fuzz.WeightedRatio(sourceRaw, candRaw);

        return null;
    }

    /// <summary>
    /// A score <see cref="RatioPreNormalized"/> cannot exceed for two non-empty normalized keys,
    /// in about a fiftieth of its time. Every score FuzzySharp's WeightedRatio takes the maximum
    /// of is a Levenshtein ratio with substitutions costing two, which is 2·LCS / (len1 + len2),
    /// and a common subsequence can hold no more of a character than both strings have. So a pair
    /// that shares few characters cannot score high; neither can one whose lengths differ by half
    /// again, where WeightedRatio scales its partial scores by 0.9 (0.6 past eight times). The one
    /// case with no cheap bound is a shared word, which token-set scoring can lift to 100.
    /// </summary>
    public static double WeightedRatioCeiling(FuzzyKey a, FuzzyKey b)
    {
        int length1 = a.Text.Length, length2 = b.Text.Length;
        if (length1 == 0 || length2 == 0)
            return 100;

        // Each rounding on the way (the ratios, then WeightedRatio's result) adds at most half a point.
        const double rounding = 1;
        var plain = Bound(a.Chars, b.Chars);
        var lengthRatio = (double)Math.Max(length1, length2) / Math.Min(length1, length2);
        if (lengthRatio >= 1.5)
            return Math.Max(plain, lengthRatio > 8 ? 60 : 90) + rounding;
        if (SharesToken(a.Tokens, b.Tokens))
            return 100;
        return Math.Max(plain, 0.95 * Math.Max(Bound(a.SortedJoinChars, b.SortedJoinChars), Bound(a.TokenSetChars, b.TokenSetChars)))
            + rounding;
    }

    private static double Bound(char[] a, char[] b)
    {
        if (a.Length + b.Length == 0)
            return 0;
        int i = 0, j = 0, common = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j])
            {
                common++;
                i++;
                j++;
            }
            else if (a[i] < b[j])
                i++;
            else
                j++;
        }
        return 200.0 * common / (a.Length + b.Length);
    }

    private static bool SharesToken(string[] a, string[] b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            var order = string.CompareOrdinal(a[i], b[j]);
            if (order == 0)
                return true;
            if (order < 0)
                i++;
            else
                j++;
        }
        return false;
    }

    // FuzzySharp's own tokenization for its token-sort and token-set scores.
    [GeneratedRegex(@"\s+")]
    internal static partial Regex TokenSeparator();
}

/// <summary>
/// A normalized key with the character counts <see cref="FuzzyTextMatch.WeightedRatioCeiling"/>
/// reads, worked out once per key instead of once per pair.
/// </summary>
public sealed class FuzzyKey
{
    public FuzzyKey(string text)
    {
        Text = text;
        var tokens = FuzzyTextMatch.TokenSeparator().Split(text).Where(t => t.Length > 0).ToArray();
        Array.Sort(tokens, StringComparer.Ordinal);
        Tokens = tokens.Distinct(StringComparer.Ordinal).ToArray();
        Chars = SortedChars(text);
        SortedJoinChars = SortedChars(string.Join(' ', tokens));
        TokenSetChars = SortedChars(string.Join(' ', Tokens));
    }

    public string Text { get; }

    internal char[] Chars { get; }

    /// <summary>What token-sort compares: every word, sorted, joined by single spaces.</summary>
    internal char[] SortedJoinChars { get; }

    /// <summary>What token-set compares when no word is shared: each word once.</summary>
    internal char[] TokenSetChars { get; }

    /// <summary>Distinct words in ordinal order.</summary>
    internal string[] Tokens { get; }

    private static char[] SortedChars(string value)
    {
        var chars = value.ToCharArray();
        Array.Sort(chars);
        return chars;
    }
}
