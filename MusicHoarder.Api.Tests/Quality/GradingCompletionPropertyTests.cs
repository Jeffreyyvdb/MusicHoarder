using System.Text.Json;
using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class GradingCompletionPropertyTests
{
    private const int Budget = 4096;

    private static readonly Gen<string> Word = Gen.String[Gen.Char['a', 'z'], 1, 8];

    // Replies that hold no grade, in the shapes gpt-oss produced and a reasoning model's cut-off thought.
    private static readonly Gen<string> GradelessContent = Gen.OneOf(
        Gen.Const("{ }"),
        Word.Array[1, 6].Select(words => "{\"analysis\":\"" + string.Join(' ', words) + " \"\n\n}"),
        Gen.Int[0, 200].Select(n => "{\"final{\"" + new string(' ', n)),
        Word.Array[1, 6].Select(words => "The change log has {\"field\": \"" + string.Join(' ', words) + "\"} so"));

    private static readonly Gen<ChatCompletionResult> GradelessReply = Gen.Select(
        GradelessContent,
        Gen.OneOf<string?>("stop", "length", null),
        Gen.Bool,
        (content, finish, fromReasoning) => new ChatCompletionResult(content, 10, 10, finish, fromReasoning));

    private static readonly Gen<ChatCompletionResult> GradedReply =
        Gen.Int[0, 100].Select(score => new ChatCompletionResult($"{{\"score\": {score}}}", 10, 10, "stop"));

    [Fact]
    [Trait("Regression", "52e85176")]
    [Trait("Regression", "9cb165d8")]
    public void A_grade_in_any_of_the_first_three_replies_is_returned_and_nothing_is_asked_after_it()
    {
        Gen.Select(GradelessReply.List[0, 5], GradedReply).Sample((gradeless, graded) =>
        {
            var client = new ScriptedChatClient([.. gradeless, graded]);
            var request = RequestAsync(client);

            if (gradeless.Count < 3)
            {
                var (grade, raw) = request.GetAwaiter().GetResult();
                Assert.Equal(graded.Content, raw);
                Assert.Equal(QualityGradingPrompt.Parse(graded.Content).Score, grade.Score);
                Assert.Equal(gradeless.Count + 1, client.Requests.Count);
            }
            else
            {
                Assert.Throws<JsonException>(() => request.GetAwaiter().GetResult());
                Assert.Equal(GradingCompletion.MaxAttempts, client.Requests.Count);
            }
        });
    }

    [Fact]
    [Trait("Regression", "9cb165d8")]
    public void The_budget_grows_only_after_a_reply_that_ran_out_while_reasoning()
    {
        Gen.Select(GradelessReply.List[0, 2], GradedReply).Sample((gradeless, graded) =>
        {
            var client = new ScriptedChatClient([.. gradeless, graded]);
            RequestAsync(client).GetAwaiter().GetResult();

            for (var i = 1; i < client.Requests.Count; i++)
            {
                var previous = gradeless[i - 1];
                var before = client.Requests[i - 1].MaxTokens;
                var expected = previous is { FromReasoning: true, FinishReason: "length" }
                    ? Math.Min(before * 2, 16384)
                    : before;
                Assert.Equal(expected, client.Requests[i].MaxTokens);
            }
        });
    }

    [Fact]
    [Trait("Regression", "83dce19b")]
    public void A_grades_attempts_count_every_http_request_its_replies_took() =>
        Gen.Int[0, 4].Array[0, 6].Sample(httpAttempts =>
        {
            var stats = new GradingCallStats();
            foreach (var attempts in httpAttempts)
                stats.Add(new ChatCompletionResult("{}", 10, 10, HttpAttempts: attempts));

            Assert.Equal(httpAttempts.Sum(attempts => Math.Max(1, attempts)), stats.Attempts);
        });

    private static Task<(GradingResult Grade, string RawContent)> RequestAsync(ScriptedChatClient client) =>
        GradingCompletion.RequestGradeAsync(
            client,
            [new ChatMessage("user", "grade")],
            new QualityGradingOptions { MaxOutputTokens = Budget },
            NullLogger.Instance,
            CancellationToken.None);

    private sealed class ScriptedChatClient(IReadOnlyList<ChatCompletionResult> replies) : IChatCompletionClient
    {
        public List<ChatCompletionRequest> Requests { get; } = [];
        public bool IsConfigured => true;

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(replies[Requests.Count - 1]);
        }
    }
}
