using System.Net;
using System.Text;
using System.Text.Json;
using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class OpenAiCompatibleChatClientPropertyTests
{
    private static readonly Gen<string?> BlankContent = Gen.OneOf<string?>(null, "", " ", "\n", "  \t ");

    private static readonly Gen<string> Answer = Gen.String[Gen.OneOf(
        Gen.Char['a', 'z'], Gen.Char['0', '9'], Gen.Const('{'), Gen.Const('}'), Gen.Const('"'), Gen.Const(':'),
        Gen.Const(' '), Gen.Const('\n')), 1, 80].Where(s => !string.IsNullOrWhiteSpace(s));

    [Fact]
    [Trait("Regression", "#106")]
    public void An_empty_answer_falls_back_to_the_reasoning_channel()
    {
        Gen.Select(BlankContent, Answer, Gen.OneOf("reasoning", "reasoning_content"))
            .Sample((content, reasoning, field) =>
            {
                var body = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["message"] = new Dictionary<string, object?> { ["content"] = content, [field] = reasoning },
                            ["finish_reason"] = "length",
                        },
                    },
                    usage = new { prompt_tokens = 10, completion_tokens = 700 },
                });

                var result = Client(body)
                    .CompleteAsync(new ChatCompletionRequest([new ChatMessage("user", "grade")], 0.0, 700))
                    .GetAwaiter().GetResult();

                Assert.Equal(reasoning, result.Content);
            });
    }

    private static OpenAiCompatibleChatClient Client(string body) =>
        new(
            new HttpClient(new FixedHandler(body)),
            new FixedOptions(new QualityGradingOptions
            {
                Enabled = true, ApiKey = "sk-test", BaseUrl = "https://openrouter.ai/api/v1", Model = "m",
            }),
            NullLogger<OpenAiCompatibleChatClient>.Instance);

    private sealed class FixedHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class FixedOptions(QualityGradingOptions value) : IOptionsMonitor<QualityGradingOptions>
    {
        public QualityGradingOptions CurrentValue { get; } = value;
        public QualityGradingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<QualityGradingOptions, string?> listener) => null;
    }
}
