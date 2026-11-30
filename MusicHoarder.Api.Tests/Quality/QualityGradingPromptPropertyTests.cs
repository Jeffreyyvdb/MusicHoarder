using System.Text.Json;
using CsCheck;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class QualityGradingPromptPropertyTests
{
    private static readonly Gen<string> Text = Gen.String[Gen.Char[" abcdefghij{}[]\",:"], 0, 30];

    private static readonly Gen<object> Issue = Gen.Select(
        Gen.OneOf("artist_mismatch", "album_mismatch", "wrong_year"), Gen.OneOf("low", "medium", "high"), Text,
        (code, severity, detail) => (object)new { code, severity, detail });

    private static readonly Gen<string> Prose = Gen.OneOf("", "Here is my grade:\n", "```json\n", "Thinking it over.\n\n");

    [Fact]
    [Trait("Regression", "#157")]
    public void A_reply_cut_off_anywhere_after_its_score_still_yields_that_score()
    {
        var grade = Gen.Select(
            Gen.Int[0, 100], Gen.OneOf("excellent", "good", "questionable", "wrong"), Text, Issue.Array[0, 3],
            (score, verdict, summary, issues) => (score, Json: JsonSerializer.Serialize(new { score, verdict, summary, issues })));

        (from g in grade
         let scoreEnd = g.Json.IndexOf(',') + 1
         from cut in Gen.Int[scoreEnd, g.Json.Length]
         from prose in Prose
         select (g.score, Reply: prose + g.Json[..cut]))
            .Sample((score, reply) => Assert.Equal(score, QualityGradingPrompt.Parse(reply).Score));
    }

    private static readonly Gen<string> Noise =
        Gen.String[Gen.Char['a', 'z'], 1, 8].Array[0, 6].Select(words => string.Join(' ', words));

    private static readonly Gen<string> GradelessKey = Gen.OneOf(
        Gen.OneOf("analysis", "reasoning", "summary", "notes", "commentary"),
        Gen.String[Gen.Char['a', 'z'], 1, 8].Where(k => k is not ("score" or "verdict" or "final")));

    private static readonly Gen<string> GradelessObject =
        Gen.Select(GradelessKey, Noise).Array[0, 4].Select(fields =>
            JsonSerializer.Serialize(fields.DistinctBy(f => f.Item1).ToDictionary(f => f.Item1, f => f.Item2)));

    [Fact]
    [Trait("Regression", "011a3a64")]
    public void A_reply_without_a_score_or_a_verdict_holds_no_grade()
    {
        Gen.Select(Noise, GradelessObject, Noise).Sample((before, json, after) =>
            Assert.False(QualityGradingPrompt.TryParse($"{before}{json}{after}", out _)));
    }

    [Fact]
    [Trait("Regression", "011a3a64")]
    public void A_grade_leaked_as_a_string_under_final_is_read_as_that_grade()
    {
        Gen.Select(Noise, Gen.Int[0, 100]).Sample((analysis, score) =>
        {
            var reply = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["analysis"] = analysis,
                ["final"] = JsonSerializer.Serialize(new { score }),
            });

            Assert.True(QualityGradingPrompt.TryParse(reply, out var grade));
            Assert.Equal(score, grade.Score);
        });
    }
}
