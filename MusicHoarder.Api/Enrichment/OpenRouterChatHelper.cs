using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Enrichment;

internal readonly record struct OpenRouterChatResult(
    bool IsSuccess,
    HttpStatusCode StatusCode,
    string? Content,
    string? ErrorBody);

/// <summary>
/// Shared OpenRouter JSON chat-completion transport and JSON recovery helpers used by lyrics
/// enrichment services (<see cref="LlmLyricsAligner"/> and <see cref="LyricsTranslationService"/>).
/// </summary>
internal static class OpenRouterChatHelper
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>POSTs a JSON chat-completion to the OpenRouter endpoint with reasoning OFF (fast path).</summary>
    internal static async Task<OpenRouterChatResult> SendJsonChatAsync(
        HttpClient httpClient,
        QualityGradingOptions creds,
        string model,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var url = $"{creds.BaseUrl.TrimEnd('/')}/chat/completions";

        var body = new ChatRequest(
            model,
            [new ChatReqMessage("system", systemPrompt), new ChatReqMessage("user", userPrompt)],
            Temperature: 0,
            MaxTokens: maxTokens,
            ResponseFormat: new ResponseFormat("json_object"));

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", creds.ApiKey);
        if (!string.IsNullOrWhiteSpace(creds.Referer))
            req.Headers.TryAddWithoutValidation("HTTP-Referer", creds.Referer);
        if (!string.IsNullOrWhiteSpace(creds.AppTitle))
            req.Headers.TryAddWithoutValidation("X-Title", creds.AppTitle);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var resp = await httpClient.SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            var errorBody = await resp.Content.ReadAsStringAsync(cts.Token);
            return new OpenRouterChatResult(false, resp.StatusCode, null, errorBody);
        }

        var parsed = await resp.Content.ReadFromJsonAsync<ChatResponse>(Json, cts.Token);
        return new OpenRouterChatResult(
            true,
            resp.StatusCode,
            parsed?.Choices?.FirstOrDefault()?.Message?.Content,
            null);
    }

    /// <summary>Closes a <c>{"lines":[ ... ]}</c> payload truncated mid-array at the last complete object.</summary>
    internal static string? RepairTruncatedArrayJson(string json)
    {
        var lastClose = json.LastIndexOf('}');
        if (lastClose <= 0)
            return null;
        var candidate = json[..(lastClose + 1)] + "]}";
        try
        {
            using var _ = JsonDocument.Parse(candidate);
            return candidate;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? ExtractJson(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        return start >= 0 && end > start ? content[start..(end + 1)] : null;
    }

    internal static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    // --- request/response DTOs ---

    private sealed record ChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatReqMessage> Messages,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("response_format")] ResponseFormat ResponseFormat);

    private sealed record ChatReqMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed record ResponseFormat([property: JsonPropertyName("type")] string Type);

    private sealed record ChatResponse(
        [property: JsonPropertyName("choices")] List<ChatChoice>? Choices);

    private sealed record ChatChoice(
        [property: JsonPropertyName("message")] ChatRespMessage? Message);

    private sealed record ChatRespMessage(
        [property: JsonPropertyName("content")] string? Content);
}
