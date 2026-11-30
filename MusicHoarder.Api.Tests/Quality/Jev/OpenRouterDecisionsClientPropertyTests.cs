using CsCheck;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Quality.Jev;

namespace MusicHoarder.Api.Tests.Quality.Jev;

public class OpenRouterDecisionsClientPropertyTests
{
    /// <summary>Base URLs, and whether each is OpenRouter's.</summary>
    private static readonly (string Url, bool OpenRouter)[] BaseUrls =
    [
        ("https://openrouter.ai/api/v1", true),
        ("https://openrouter.ai/api/alpha", true),
        ("https://eu.openrouter.ai/api/v1", true),
        ("https://api.openai.com/v1", false),
        ("https://api.groq.com/openai/v1", false),
        ("https://openrouter.ai.attacker.example/api/v1", false),
        ("https://notopenrouter.ai/api/v1", false),
        ("http://localhost:11434/v1", false),
    ];

    [Fact]
    [Trait("Regression", "83dce19b")]
    public void The_grading_key_goes_to_the_decisions_api_only_when_both_ends_are_openrouter() =>
        Gen.Select(Gen.Int[0, BaseUrls.Length - 1], Gen.Int[0, BaseUrls.Length - 1]).Sample((grading, decisions) =>
        {
            var configured = OpenRouterDecisionsClient.IsTrialConfigured(
                new JevGradingOptions { Enabled = true, BaseUrl = BaseUrls[decisions].Url },
                new QualityGradingOptions { Enabled = true, ApiKey = "sk-test", BaseUrl = BaseUrls[grading].Url });

            Assert.Equal(BaseUrls[grading].OpenRouter && BaseUrls[decisions].OpenRouter, configured);
        });
}
