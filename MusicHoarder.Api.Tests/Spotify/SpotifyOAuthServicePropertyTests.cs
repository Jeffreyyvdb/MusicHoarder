using System.Net;
using System.Text;
using System.Text.Json;
using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyOAuthServicePropertyTests
{
    private static readonly Gen<string> Code = Gen.OneOf(
        "invalid_client", "invalid_grant", "invalid_request", "unauthorized_client", "unsupported_grant_type");

    private static readonly Gen<string> Description =
        Gen.String[Gen.OneOf(Gen.Char['a', 'z'], Gen.Const(' ')), 1, 40].Where(s => !string.IsNullOrWhiteSpace(s));

    private static readonly Gen<HttpStatusCode> FailureStatus = Gen.OneOf(
        HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.InternalServerError);

    [Fact]
    [Trait("Regression", "#49")]
    public void A_failed_token_exchange_reports_spotifys_own_error_and_description()
    {
        using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

        Gen.Select(Code, Description, FailureStatus)
            .Sample((code, description, status) =>
            {
                var body = JsonSerializer.Serialize(new { error = code, error_description = description });
                var service = new SpotifyOAuthService(
                    new SingleContextScopeFactory(db),
                    new HttpClient(new FixedHandler(status, body)),
                    new TestOwnerLookupService(),
                    Microsoft.Extensions.Options.Options.Create(new SpotifyOptions { ClientId = "id", ClientSecret = "secret" }),
                    NullLogger<SpotifyOAuthService>.Instance);

                var result = service.ExchangeCodeAsync("auth-code", "https://app.example/api/spotify/relay").GetAwaiter().GetResult();

                Assert.False(result.Success);
                Assert.Contains(code, result.Error);
                Assert.Contains(description.Trim(), result.Error);
            }, threads: 1, iter: 50);
    }

    private sealed class FixedHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class SingleContextScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
        public void Dispose() { }
    }
}
