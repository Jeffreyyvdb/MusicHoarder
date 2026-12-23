using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Navidrome;

public class NavidromeSubsonicClientTests
{
    private const string Password = "s3cret-pw";

    [Fact]
    public async Task Star_BuildsSaltedTokenAuthUrl()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var client = Client(handler);

        await client.StarAsync("song-123", default);

        var uri = handler.LastRequest!;
        Assert.Equal("/rest/star.view", uri.AbsolutePath);
        var q = HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("admin", q["u"]);
        Assert.Equal("musichoarder", q["c"]);
        Assert.Equal("json", q["f"]);
        Assert.Equal("song-123", q["id"]);

        // The token is md5(password + salt) — never the raw password.
        var salt = q["s"]!;
#pragma warning disable CA5351 // Subsonic protocol mandates MD5(password + salt) for token auth.
        var expected = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(Password + salt)));
#pragma warning restore CA5351
        Assert.Equal(expected, q["t"]);
        Assert.DoesNotContain(Password, uri.Query);
    }

    [Fact]
    public async Task GetStarredSongs_ParsesSongsAndBlankMbidToNull()
    {
        const string json = """
        {"subsonic-response":{"status":"ok","starred2":{"song":[
          {"id":"a","title":"So Fast","artist":"Juice WRLD","album":"Leaks","path":"Juice WRLD/Leaks/So Fast.mp3","musicBrainzId":"","duration":156,"suffix":"mp3"},
          {"id":"b","title":"RoboCop","artist":"Kanye West","path":"Kanye West/808s/07 - RoboCop.flac","musicBrainzId":"202b37a8","duration":274,"suffix":"flac"}
        ]}}}
        """;
        var client = Client(new CapturingHandler(json));

        var songs = await client.GetStarredSongsAsync(default);

        Assert.Equal(2, songs.Count);
        Assert.Equal("a", songs[0].Id);
        Assert.Null(songs[0].MusicBrainzId); // "" normalized to null
        Assert.Equal(156, songs[0].DurationSeconds);
        Assert.Equal("202b37a8", songs[1].MusicBrainzId);
        Assert.Equal("Kanye West/808s/07 - RoboCop.flac", songs[1].Path);
    }

    [Fact]
    public async Task GetStarredSongs_EmptyWhenNoStarredElement()
    {
        var client = Client(new CapturingHandler("""{"subsonic-response":{"status":"ok"}}"""));
        Assert.Empty(await client.GetStarredSongsAsync(default));
    }

    [Fact]
    public async Task FailedEnvelope_ThrowsNavidromeApiException()
    {
        var json = """{"subsonic-response":{"status":"failed","error":{"code":40,"message":"Wrong username or password"}}}""";
        var client = Client(new CapturingHandler(json));

        var ex = await Assert.ThrowsAsync<NavidromeApiException>(() => client.PingAsyncThrowing(default));
        Assert.Equal(40, ex.Code);
    }

    [Fact]
    public async Task Ping_ReturnsFalseOnFailure_WithoutThrowing()
    {
        var client = Client(new CapturingHandler("""{"subsonic-response":{"status":"failed","error":{"code":40,"message":"nope"}}}"""));
        Assert.False(await client.PingAsync(default));
    }

    [Fact]
    public async Task ForConnection_StaysPinnedToCapturedServerEvenWhenLiveOptionsChange()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var monitor = new MutableOptionsMonitor<NavidromeOptions>(new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
        });
        var client = new NavidromeSubsonicClient(
            new HttpClient(handler), monitor, NullLogger<NavidromeSubsonicClient>.Instance);
        var bound = client.ForConnection(NavidromeConnection.From(monitor.CurrentValue)!);

        // Live options switch to server B before the bound client sends its next request.
        monitor.CurrentValue = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-b:4533",
            Username = "bob",
            Password = "pw-b",
        };

        await bound.StarAsync("navA-song-1", default);

        var uri = handler.LastRequest!;
        Assert.Equal("nav-a", uri.Host);
        Assert.Equal("alice", HttpUtility.ParseQueryString(uri.Query)["u"]);
    }

    [Fact]
    public async Task StarBatch_EncodesRepeatedIdParamsInSingleRequest()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var client = Client(handler);

        await client.StarBatchAsync(["id-1", "id-2", "id-3"], default);

        Assert.Single(handler.Requests);
        var uri = handler.Requests[0];
        Assert.Equal("/rest/star.view", uri.AbsolutePath);
        var ids = HttpUtility.ParseQueryString(uri.Query).GetValues("id");
        Assert.NotNull(ids);
        Assert.Equal(["id-1", "id-2", "id-3"], ids);
    }

    [Fact]
    public async Task UnstarBatch_EncodesRepeatedIdParamsInSingleRequest()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var client = Client(handler);

        await client.UnstarBatchAsync(["id-a", "id-b"], default);

        Assert.Single(handler.Requests);
        var uri = handler.Requests[0];
        Assert.Equal("/rest/unstar.view", uri.AbsolutePath);
        var ids = HttpUtility.ParseQueryString(uri.Query).GetValues("id");
        Assert.NotNull(ids);
        Assert.Equal(["id-a", "id-b"], ids);
    }

    [Fact]
    public async Task StarBatch_ChunksLargeListsIntoBoundedBatches()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var client = Client(handler);
        var ids = Enumerable.Range(1, 120).Select(i => $"song-{i}").ToList();

        await client.StarBatchAsync(ids, default);

        Assert.Equal(3, handler.Requests.Count);
        var counts = handler.Requests
            .Select(r => HttpUtility.ParseQueryString(r.Query).GetValues("id")!.Length)
            .ToArray();
        Assert.Equal([50, 50, 20], counts);

        var sentIds = handler.Requests
            .SelectMany(r => HttpUtility.ParseQueryString(r.Query).GetValues("id")!)
            .ToList();
        Assert.Equal(ids, sentIds);
    }

    [Fact]
    public async Task StarBatch_SplitsToStayUnder4KbUrlLimit()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var client = Client(handler);
        // 40 IDs of 150 chars each would exceed 6 KB in a single GET request if only count-chunked.
        var ids = Enumerable.Range(1, 40).Select(i => $"{i:D3}-" + new string('x', 146)).ToList();

        await client.StarBatchAsync(ids, default);

        Assert.True(handler.Requests.Count > 1);
        Assert.All(handler.Requests, uri => Assert.True(uri.AbsoluteUri.Length < 4096, $"URL length {uri.AbsoluteUri.Length} >= 4096"));
        var sentIds = handler.Requests
            .SelectMany(r => HttpUtility.ParseQueryString(r.Query).GetValues("id")!)
            .ToList();
        Assert.Equal(ids, sentIds);
    }

    [Fact]
    public async Task StarBatch_EmptyList_SendsNoRequests()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var client = Client(handler);

        await client.StarBatchAsync([], default);
        await client.UnstarBatchAsync([], default);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ForConnection_BatchCallsStayPinnedToCapturedServer()
    {
        var handler = new CapturingHandler("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        var monitor = new MutableOptionsMonitor<NavidromeOptions>(new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-a:4533",
            Username = "alice",
            Password = "pw-a",
        });
        var client = new NavidromeSubsonicClient(
            new HttpClient(handler), monitor, NullLogger<NavidromeSubsonicClient>.Instance);
        var bound = client.ForConnection(NavidromeConnection.From(monitor.CurrentValue)!);

        monitor.CurrentValue = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://nav-b:4533",
            Username = "bob",
            Password = "pw-b",
        };

        await bound.StarBatchAsync(["navA-1", "navA-2"], default);
        await bound.UnstarBatchAsync(["navA-3"], default);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, uri =>
        {
            Assert.Equal("nav-a", uri.Host);
            Assert.Equal("alice", HttpUtility.ParseQueryString(uri.Query)["u"]);
        });
    }

    private static INavidromeClient Client(CapturingHandler handler)
    {
        var opts = new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "http://navidrome:4533",
            Username = "admin",
            Password = Password,
        };
        return new NavidromeSubsonicClient(
            new HttpClient(handler),
            new StaticMonitor<NavidromeOptions>(opts),
            NullLogger<NavidromeSubsonicClient>.Instance);
    }

    private sealed class CapturingHandler(string responseJson) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public Uri? LastRequest => Requests.Count > 0 ? Requests[^1] : null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}

internal static class NavidromeClientTestExtensions
{
    /// <summary>Ping variant that surfaces the exception, to assert the failed-envelope path.</summary>
    public static async Task PingAsyncThrowing(this INavidromeClient client, CancellationToken ct)
    {
        // GetStarredSongsAsync goes through the same SendAsync envelope check as ping but rethrows.
        await client.GetStarredSongsAsync(ct);
    }
}
