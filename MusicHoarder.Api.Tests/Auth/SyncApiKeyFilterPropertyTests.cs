using System.Net;
using CsCheck;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Auth;

public class SyncApiKeyFilterPropertyTests
{
    private const string Key = "dummy-sync-key-0123456789-abcdefghijklmnopqrstuvwxyz";
    private static readonly string[] Addresses = ["10.0.0.2", "10.0.0.3"];

    /// <summary>Each request: its address, and whether it carries the right key (one in five does).</summary>
    private static readonly Gen<(int Address, bool Correct)[]> Requests =
        Gen.Select(Gen.Int[0, Addresses.Length - 1], Gen.Int[0, 4], (address, roll) => (address, roll == 0)).Array[1, 30];

    [Fact]
    [Trait("Regression", "f81c4b61")]
    public Task The_right_sync_key_is_accepted_whatever_failures_its_address_has_piled_up() =>
        Requests.SampleAsync(async requests =>
        {
            var opts = new SyncOptions { Mode = SyncMode.Receive, ApiKey = Key, SyncedSourceDirectory = "/dummy/synced" };
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var filter = new SyncApiKeyFilter(new Monitor(opts), cache, NullLogger<SyncApiKeyFilter>.Instance);
            var throttled = new bool[Addresses.Length];

            for (var i = 0; i < requests.Length; i++)
            {
                var (address, correct) = requests[i];
                var status = await CallAsync(filter, Addresses[address], correct ? Key : $"wrong-{i}");
                if (correct)
                {
                    Assert.Equal(StatusCodes.Status200OK, status);
                    continue;
                }
                Assert.Contains(status, new[] { StatusCodes.Status401Unauthorized, StatusCodes.Status429TooManyRequests });
                if (throttled[address])
                    Assert.Equal(StatusCodes.Status429TooManyRequests, status);
                throttled[address] |= status == StatusCodes.Status429TooManyRequests;
            }
        });

    private static async Task<int> CallAsync(SyncApiKeyFilter filter, string ip, string key)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        http.Request.Headers[SyncApiKeyFilter.HeaderName] = key;
        var result = await filter.InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http), _ => ValueTask.FromResult<object?>(Results.Ok()));
        return ((IStatusCodeHttpResult)result!).StatusCode ?? StatusCodes.Status200OK;
    }

    private sealed class Monitor(SyncOptions o) : IOptionsMonitor<SyncOptions>
    {
        public SyncOptions CurrentValue => o;
        public SyncOptions Get(string? name) => o;
        public IDisposable? OnChange(Action<SyncOptions, string?> listener) => null;
    }
}
