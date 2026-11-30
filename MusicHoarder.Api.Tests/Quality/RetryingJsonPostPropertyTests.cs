using System.Net;
using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Quality;

namespace MusicHoarder.Api.Tests.Quality;

public class RetryingJsonPostPropertyTests
{
    private static readonly Gen<int> Transient = Gen.OneOf(Gen.Const(429), Gen.Int[500, 599]);

    [Fact]
    [Trait("Regression", "#174")]
    public void A_run_of_rate_limits_and_server_errors_shorter_than_the_retry_budget_still_returns_the_answer()
    {
        (from maxRetries in Gen.Int[0, 4]
         from failures in Transient.Array[0, maxRetries]
         select (maxRetries, failures))
            .Sample((maxRetries, failures) =>
            {
                var handler = new Scripted(failures);
                var (body, attempts) = Send(handler, maxRetries);

                Assert.Equal("""{"ok":true}""", body);
                Assert.Equal(failures.Length + 1, attempts);
            });
    }

    [Fact]
    [Trait("Regression", "#174")]
    public void A_client_error_other_than_429_is_never_retried()
    {
        Gen.Int[400, 499].Where(status => status != 429).Sample(status =>
        {
            var handler = new Scripted([status]);

            Assert.Throws<HttpRequestException>(() => Send(handler, maxRetries: 3));
            Assert.Equal(1, handler.Calls);
        });
    }

    private static (string Body, int Attempts) Send(Scripted handler, int maxRetries)
    {
        using var http = new HttpClient(handler);
        return RetryingJsonPost.SendAsync(
                http, "https://llm.test/chat/completions", "{}", new QualityGradingOptions { ApiKey = "k" },
                maxRetries, timeoutSeconds: 30, "Chat completion", NullLogger.Instance, CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    /// <summary>Answers with each scripted failure in turn (asking to retry at once), then succeeds.</summary>
    private sealed class Scripted(int[] failures) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var call = Calls++;
            if (call >= failures.Length)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""") });

            var response = new HttpResponseMessage((HttpStatusCode)failures[call])
            {
                Content = new StringContent("""{"error":{"message":"busy"}}"""),
            };
            response.Headers.TryAddWithoutValidation("Retry-After", "0");
            return Task.FromResult(response);
        }
    }
}
