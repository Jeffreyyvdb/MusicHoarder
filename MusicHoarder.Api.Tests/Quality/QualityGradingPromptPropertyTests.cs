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
}
