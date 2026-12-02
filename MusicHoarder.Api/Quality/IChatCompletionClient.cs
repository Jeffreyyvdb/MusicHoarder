using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Quality;

public record ChatMessage(string Role, string Content);

public record ChatCompletionRequest(
    IReadOnlyList<ChatMessage> Messages,
    double Temperature,
    int MaxTokens,
    bool JsonResponse = true,
    QualityGradingOptions? Options = null);

/// <param name="FinishReason">Why the model stopped (<c>stop</c>, <c>length</c>…), as the endpoint reported it.</param>
/// <param name="FromReasoning">
/// True when the message's <c>content</c> was empty and <paramref name="Content"/> is the model's
/// reasoning channel instead — what a reasoning model leaves when it runs out of tokens mid-thought.
/// </param>
/// <param name="Provider">Which upstream served the request, when a router such as OpenRouter says so.</param>
/// <param name="CostUsd">What the request cost in USD (<c>usage.cost</c>), when the endpoint reports it (OpenRouter does).</param>
/// <param name="HttpAttempts">HTTP requests this reply took, transient-failure retries included.</param>
public record ChatCompletionResult(
    string Content,
    int? PromptTokens,
    int? CompletionTokens,
    string? FinishReason = null,
    bool FromReasoning = false,
    string? Provider = null,
    decimal? CostUsd = null,
    int HttpAttempts = 1);

/// <summary>
/// Minimal client for an OpenAI-compatible <c>/chat/completions</c> endpoint. One method, no
/// streaming — the grader only needs a single JSON object back per call.
/// </summary>
public interface IChatCompletionClient
{
    /// <summary>True when a base URL + API key + model are configured. Callers no-op when false.</summary>
    bool IsConfigured { get; }

    /// <summary>True when credentials exist and the <c>ai-grading:chat</c> module is enabled at runtime.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(IsConfigured);

    /// <summary>
    /// <see cref="IsAvailableAsync"/> judged against one options snapshot, so a caller that threads that
    /// snapshot into <see cref="ChatCompletionRequest.Options"/> checks the same credentials it sends.
    /// </summary>
    Task<bool> IsAvailableForAsync(QualityGradingOptions options, CancellationToken ct = default) => IsAvailableAsync(ct);

    Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct = default);
}
