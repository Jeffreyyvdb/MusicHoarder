using System.Net;
using System.Text;
using System.Text.Json;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Enrichment;

public class OpenRouterChatHelperTests
{
    [Fact]
    public async Task SendJsonChatAsync_ConstructsPayloadAndHeaders_AndReturnsParsedContent()
    {
        HttpRequestMessage? captured = null;
        string? capturedBody = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            captured = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = """{"ok":true}""" } } },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json"),
            };
        });

        var creds = new QualityGradingOptions
        {
            BaseUrl = "https://openrouter.test/api/v1/",
            ApiKey = "sk-secret-key",
            Referer = "https://example.test/app",
            AppTitle = "MusicHoarderTest",
        };

        var result = await OpenRouterChatHelper.SendJsonChatAsync(
            new HttpClient(handler),
            creds,
            "google/gemini-2.5-flash-lite",
            "system instructions",
            "user content",
            maxTokens: 2048,
            timeout: TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("""{"ok":true}""", result.Content);
        Assert.Null(result.ErrorBody);

        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Post, captured!.Method);
        Assert.Equal("https://openrouter.test/api/v1/chat/completions", captured.RequestUri!.ToString());
        Assert.Equal("Bearer", captured.Headers.Authorization?.Scheme);
        Assert.Equal("sk-secret-key", captured.Headers.Authorization?.Parameter);
        Assert.Equal(["https://example.test/app"], captured.Headers.GetValues("HTTP-Referer"));
        Assert.Equal(["MusicHoarderTest"], captured.Headers.GetValues("X-Title"));

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("google/gemini-2.5-flash-lite", root.GetProperty("model").GetString());
        Assert.Equal(0, root.GetProperty("temperature").GetDouble());
        Assert.Equal(2048, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("system instructions", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("user content", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task SendJsonChatAsync_OmitsBlankAttributionHeaders()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler((req, _) =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"{}"}}]}""", Encoding.UTF8, "application/json"),
            });
        });

        var creds = new QualityGradingOptions
        {
            BaseUrl = "https://openrouter.test/api/v1",
            ApiKey = "test-key",
            Referer = "   ",
            AppTitle = "",
        };

        var result = await OpenRouterChatHelper.SendJsonChatAsync(
            new HttpClient(handler),
            creds,
            "test/model",
            "sys",
            "usr",
            512,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(captured);
        Assert.False(captured!.Headers.Contains("HTTP-Referer"));
        Assert.False(captured.Headers.Contains("X-Title"));
    }

    [Fact]
    public async Task SendJsonChatAsync_NonSuccessStatus_ReturnsStatusAndRawErrorBody()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("rate limit exceeded", Encoding.UTF8, "text/plain"),
        }));

        var creds = new QualityGradingOptions
        {
            BaseUrl = "https://openrouter.test/api/v1",
            ApiKey = "test-key",
        };

        var result = await OpenRouterChatHelper.SendJsonChatAsync(
            new HttpClient(handler),
            creds,
            "test/model",
            "sys",
            "usr",
            512,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(HttpStatusCode.TooManyRequests, result.StatusCode);
        Assert.Null(result.Content);
        Assert.Equal("rate limit exceeded", result.ErrorBody);
    }

    [Fact]
    public async Task SendJsonChatAsync_CancelsWhenLinkedTimeoutElapses()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var creds = new QualityGradingOptions
        {
            BaseUrl = "https://openrouter.test/api/v1",
            ApiKey = "test-key",
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenRouterChatHelper.SendJsonChatAsync(
                new HttpClient(handler),
                creds,
                "test/model",
                "sys",
                "usr",
                512,
                TimeSpan.FromMilliseconds(50),
                CancellationToken.None));
    }

    [Fact]
    public async Task SendJsonChatAsync_RespectsCallerCancellationToken()
    {
        using var callerCts = new CancellationTokenSource();
        var handler = new StubHandler(async (_, ct) =>
        {
            callerCts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var creds = new QualityGradingOptions
        {
            BaseUrl = "https://openrouter.test/api/v1",
            ApiKey = "test-key",
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenRouterChatHelper.SendJsonChatAsync(
                new HttpClient(handler),
                creds,
                "test/model",
                "sys",
                "usr",
                512,
                TimeSpan.FromSeconds(30),
                callerCts.Token));
    }

    [Theory]
    [InlineData("""{"a":1}""", """{"a":1}""")]
    [InlineData("```json\n{\"a\":1}\n```", """{"a":1}""")]
    [InlineData("prefix {\"a\":{\"b\":2}} suffix", """{"a":{"b":2}}""")]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("no json here", null)]
    [InlineData("}{", null)]
    public void ExtractJson_ExtractsOuterJsonObject(string? input, string? expected)
    {
        Assert.Equal(expected, OpenRouterChatHelper.ExtractJson(input));
    }

    [Fact]
    public void RepairTruncatedArrayJson_ClosesValidTruncatedArrayAtLastCompleteObject()
    {
        const string truncated = """{"lines":[{"line":0,"startWord":0},{"line":1,"startWord":5},{"line":2,"start""";

        var repaired = OpenRouterChatHelper.RepairTruncatedArrayJson(truncated);

        Assert.Equal("""{"lines":[{"line":0,"startWord":0},{"line":1,"startWord":5}]}""", repaired);
    }

    [Theory]
    [InlineData("no braces")]
    [InlineData("{}")]
    [InlineData("""{"lines":[{broken}""")]
    public void RepairTruncatedArrayJson_ReturnsNullWhenUnrecoverable(string input)
    {
        Assert.Null(OpenRouterChatHelper.RepairTruncatedArrayJson(input));
    }

    [Theory]
    [InlineData("abc", 5, "abc")]
    [InlineData("abcde", 5, "abcde")]
    [InlineData("abcdef", 5, "abcde")]
    [InlineData("", 5, "")]
    public void Truncate_CapsStringAtMaxLength(string input, int max, string expected)
    {
        Assert.Equal(expected, OpenRouterChatHelper.Truncate(input, max));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
