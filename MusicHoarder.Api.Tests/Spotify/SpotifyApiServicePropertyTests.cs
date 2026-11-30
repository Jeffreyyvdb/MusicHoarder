using System.Net;
using System.Text.Json;
using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyApiServicePropertyTests
{
    private static readonly string Empty = JsonSerializer.Serialize(new { total = 0, items = Array.Empty<object>() });

    [Fact]
    [Trait("Regression", "#243")]
    public void A_single_server_error_of_any_5xx_code_does_not_abort_a_request()
    {
        // Each sample waits out the service's real one-second first backoff, so the run is kept short.
        Gen.Int[500, 599].Sample(status =>
        {
            var handler = new Scripted(status);
            using var db = ConnectedDb();

            var result = Service(db, handler).GetLikedSongsAsync().GetAwaiter().GetResult();

            Assert.Equal(0, result.Total);
            Assert.Equal(2, handler.Calls);
        }, iter: 12);
    }

    private static MusicHoarderDbContext ConnectedDb()
    {
        var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);
        db.SpotifySettings.Add(new SpotifySettings
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            AccessToken = "test-access-token",
            RefreshToken = "test-refresh-token",
            TokenExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            ConnectedAtUtc = DateTime.UtcNow.AddHours(-1),
        });
        db.SaveChanges();
        return db;
    }

    private static SpotifyApiService Service(MusicHoarderDbContext db, HttpMessageHandler apiHandler)
    {
        var scopeFactory = new ScopeFactory(db);
        var ownerLookup = new TestOwnerLookupService();
        var oauth = new SpotifyOAuthService(
            scopeFactory, new HttpClient(new Scripted(200)), ownerLookup,
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()), NullLogger<SpotifyOAuthService>.Instance);
        return new SpotifyApiService(
            scopeFactory, oauth, new HttpClient(apiHandler), new MemoryCache(new MemoryCacheOptions()), ownerLookup,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/s", DestinationDirectory = "/d" }),
            NullLogger<SpotifyApiService>.Instance);
    }

    /// <summary>Answers the first request with <paramref name="firstStatus"/> and every later one with an empty page.</summary>
    private sealed class Scripted(int firstStatus) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var status = Interlocked.Increment(ref _calls) == 1 ? (HttpStatusCode)firstStatus : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK ? Empty : "{}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class ScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(new Provider(db));
    }

    private sealed class Scope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;
        public void Dispose() { }
    }

    private sealed class Provider(MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
    }
}
