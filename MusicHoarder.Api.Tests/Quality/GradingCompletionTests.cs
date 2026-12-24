using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Quality;
using SongQualityVerdict = MusicHoarder.Api.Persistence.SongQualityVerdict;

namespace MusicHoarder.Api.Tests.Quality;

public class GradingCompletionTests
{
    private const string Grade = """{"score": 82, "verdict": "good", "summary": "Consistent."}""";

    // Replies gpt-oss gave in production (JSON mode, some OpenRouter providers): its reasoning cut
    // off at the first quote inside it and closed, and a leaked "final" channel padded with whitespace.
    private const string AnalysisCutAtQuote =
        "{\"analysis\":\"We need to grade the enrichment result. The file has embedded tags: title \"\n\n}";

    // What the client hands back when a reasoning model ran out of tokens mid-thought: its
    // reasoning, whose quoted dossier fragments parse as objects without a grade.
    private const string ReasoningCutOff =
        """The change log has {"field": "album", "proposed": true, "applied": false} so the tag was kept. Next, the destination""";

    private static readonly IReadOnlyList<ChatMessage> Messages = [new("user", "grade")];

    [Fact]
    public async Task A_doubled_budget_never_exceeds_what_the_configuration_accepts()
    {
        var client = new ScriptedChatClient(
            new ChatCompletionResult(ReasoningCutOff, 10, 12000, "length", FromReasoning: true),
            new ChatCompletionResult(ReasoningCutOff, 10, 16384, "length", FromReasoning: true),
            new ChatCompletionResult(Grade, 10, 10, "stop"));

        await RequestAsync(client, maxOutputTokens: 12000);

        Assert.Equal([12000, 16384, 16384], client.Requests.Select(r => r.MaxTokens));
    }

    [Fact]
    public async Task Replies_that_keep_running_out_while_reasoning_fail_naming_the_budget()
    {
        var client = new ScriptedChatClient(
            new ChatCompletionResult(ReasoningCutOff, 10, 4096, "length", FromReasoning: true),
            new ChatCompletionResult(ReasoningCutOff, 10, 8192, "length", FromReasoning: true),
            new ChatCompletionResult(ReasoningCutOff, 10, 16384, "length", FromReasoning: true));

        var ex = await Assert.ThrowsAsync<JsonException>(() => RequestAsync(client));

        Assert.Equal(
            "Model reply held no grade (no score or recognised verdict); "
            + "the model spent its whole 16384-token output budget reasoning and never wrote an answer",
            ex.Message);
        Assert.Equal(GradingCompletion.MaxAttempts, client.Requests.Count);
    }

    [Fact]
    public async Task Replies_that_never_hold_a_grade_fail_with_the_finish_reason()
    {
        var client = new ScriptedChatClient(
            new ChatCompletionResult(AnalysisCutAtQuote, 10, 30, "stop"),
            new ChatCompletionResult("{ }", 10, 10, "stop"),
            new ChatCompletionResult("{ }", 10, 10, "stop"));

        var ex = await Assert.ThrowsAsync<JsonException>(() => RequestAsync(client));

        Assert.Equal(
            "Model reply held no grade (no score or recognised verdict); asked 3 times (finish_reason=stop)",
            ex.Message);
        Assert.Equal(GradingCompletion.MaxAttempts, client.Requests.Count);
    }

    [Fact]
    public async Task A_transport_failure_is_not_retried_here()
    {
        // The client already retries 429/5xx; a failure that reaches here is the caller's to record.
        var client = new ScriptedChatClient { Throw = new HttpRequestException("Chat completion returned 401.") };

        await Assert.ThrowsAsync<HttpRequestException>(() => RequestAsync(client));
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task Stats_add_up_every_reply_including_the_ones_without_a_grade()
    {
        var client = new ScriptedChatClient(
            new ChatCompletionResult(AnalysisCutAtQuote, 6000, 900, "stop", CostUsd: 0.0015m),
            new ChatCompletionResult(Grade, 6000, 1200, "stop", CostUsd: 0.0019m));
        var stats = new GradingCallStats();

        await GradingCompletion.RequestGradeAsync(
            client, Messages, new QualityGradingOptions(), NullLogger.Instance, CancellationToken.None, stats);

        Assert.Equal(2, stats.Attempts);
        Assert.Equal(12000, stats.PromptTokens);
        Assert.Equal(2100, stats.CompletionTokens);
        Assert.Equal(0.0034m, stats.CostUsd);
    }

    private static Task<(GradingResult Grade, string RawContent)> RequestAsync(
        ScriptedChatClient client, int maxOutputTokens = 4096) =>
        GradingCompletion.RequestGradeAsync(
            client,
            Messages,
            new QualityGradingOptions { MaxOutputTokens = maxOutputTokens },
            NullLogger.Instance,
            CancellationToken.None);

    private sealed class ScriptedChatClient(params ChatCompletionResult[] replies) : IChatCompletionClient
    {
        public List<ChatCompletionRequest> Requests { get; } = [];
        public Exception? Throw { get; init; }
        public bool IsConfigured => true;

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            if (Throw is not null)
                throw Throw;
            return Task.FromResult(replies[Requests.Count - 1]);
        }
    }
}
