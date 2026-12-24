using FuzzySharp;
using MusicHoarder.Api.Matching;

namespace MusicHoarder.Api.Tests.Matching;

/// <summary>
/// The artist detector skips every pair whose ceiling is under its thresholds, so a ceiling below
/// the real score loses a suggestion without a trace. These check the ceiling against FuzzySharp
/// itself, which is also what fails first if an upgrade changes how WeightedRatio scores.
/// </summary>
public class FuzzyTextMatchCeilingTests
{
    [Fact]
    public void Never_below_what_FuzzySharp_scores_for_names_that_are_almost_alike()
    {
        var random = new Random(20261130);
        for (var i = 0; i < 20_000; i++)
        {
            var name = RandomName(random);
            AssertCeilingHolds(name, Mutate(random, name));
            AssertCeilingHolds(name, RandomName(random));
        }
    }

    [Fact]
    public void Unrelated_names_of_any_length_stay_under_the_merge_threshold() =>
        Assert.True(FuzzyTextMatch.WeightedRatioCeiling(new FuzzyKey("kanye west"), new FuzzyKey("mobb deep")) < 92);

    private static void AssertCeilingHolds(string a, string b)
    {
        var score = Fuzz.WeightedRatio(a, b);
        var ceiling = FuzzyTextMatch.WeightedRatioCeiling(new FuzzyKey(a), new FuzzyKey(b));
        Assert.True(score <= ceiling, $"'{a}' / '{b}': WeightedRatio {score} above ceiling {ceiling}");
    }

    // Few letters and short words, so names share characters and words the way real ones do.
    private static string RandomName(Random random)
    {
        const string letters = "aeinorstlmdkbyzé";
        var words = new string[random.Next(1, 4)];
        for (var w = 0; w < words.Length; w++)
            words[w] = new string(Enumerable.Range(0, random.Next(1, 8)).Select(_ => letters[random.Next(letters.Length)]).ToArray());
        return string.Join(' ', words);
    }

    private static string Mutate(Random random, string name)
    {
        var chars = name.ToList();
        for (var edits = random.Next(1, 4); edits > 0 && chars.Count > 1; edits--)
        {
            var at = random.Next(chars.Count);
            switch (random.Next(4))
            {
                case 0:
                    chars.RemoveAt(at);
                    break;
                case 1:
                    chars.Insert(at, "aeiou "[random.Next(6)]);
                    break;
                case 2:
                    chars[at] = "aeiouxyz"[random.Next(8)];
                    break;
                default:
                    var words = new string(chars.ToArray()).Split(' ');
                    Array.Reverse(words);
                    chars = string.Join(' ', words).ToList();
                    break;
            }
        }
        var mutated = new string(chars.ToArray()).Trim();
        return mutated.Length == 0 ? name : mutated;
    }
}
