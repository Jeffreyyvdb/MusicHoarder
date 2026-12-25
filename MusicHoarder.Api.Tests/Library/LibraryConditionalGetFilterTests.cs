using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// The decisions the conditional GET makes, against a stamp the test controls. The one outcome that
/// must never happen is a 304 for a copy that is not the current one, so most of these are about
/// when it does <i>not</i> answer 304.
/// </summary>
public class LibraryConditionalGetFilterTests
{
    [Fact]
    public async Task Sending_the_tag_back_gets_304_without_running_the_handler()
    {
        var first = await Run(stamp: "s1");

        var second = await Run(stamp: "s1", ifNoneMatch: first.Etag);

        Assert.False(second.HandlerRan);
        Assert.Equal(304, second.Status);
        // The 304 names the tag it confirmed, so a client that lost track of it can pick it up again.
        Assert.Equal(first.Etag, second.Etag);
    }

    [Fact]
    public async Task The_tag_is_matched_weakly_and_anywhere_in_a_list()
    {
        var first = await Run(stamp: "s1");
        var strongForm = first.Etag!["W/".Length..];

        Assert.Equal(304, (await Run(stamp: "s1", ifNoneMatch: strongForm)).Status);
        Assert.Equal(304, (await Run(stamp: "s1", ifNoneMatch: $"\"other\", {first.Etag}")).Status);
    }

    [Theory]
    [InlineData("*")] // says "I hold a copy", not which one
    [InlineData("\"some-other-tag\"")]
    [InlineData("not a tag at all")]
    [InlineData("")]
    public async Task Anything_but_the_current_tag_gets_the_list(string ifNoneMatch)
    {
        var call = await Run(stamp: "s1", ifNoneMatch: ifNoneMatch);

        Assert.True(call.HandlerRan);
        Assert.Equal(200, call.Status);
    }

    [Fact]
    public async Task Without_a_stamp_the_response_carries_no_tag_and_is_never_304()
    {
        var first = await Run(stamp: "s1");

        var call = await Run(new FakeStamp(() => null), ifNoneMatch: first.Etag);

        Assert.True(call.HandlerRan);
        Assert.Equal(200, call.Status);
        Assert.Null(call.Etag);
    }

    [Fact]
    public async Task The_stamp_is_read_before_the_handler_reads_the_library()
    {
        // The order is the safety property: a tag read after the rows could be newer than them, and
        // the next request would then be told that stale rows are current.
        var order = new List<string>();
        var stamp = new FakeStamp(() =>
        {
            order.Add("stamp");
            return "s1";
        });

        await Run(stamp, handler: () =>
        {
            order.Add("handler");
            return Results.Ok(new { Count = 0 });
        });

        Assert.Equal(["stamp", "handler"], order);
    }

    [Fact]
    public async Task A_response_that_is_not_the_list_carries_no_tag()
    {
        var call = await Run(new FakeStamp(() => "s1"), handler: () => Results.NotFound());

        Assert.Equal(404, call.Status);
        Assert.Null(call.Etag);
    }

    [Fact]
    public async Task A_handler_that_throws_leaves_no_tag_on_the_response()
    {
        var http = NewContext("/songs", "", ifNoneMatch: null, new FakeStamp(() => "s1"));
        var filter = new LibraryConditionalGetFilter();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await filter.InvokeAsync(
                new DefaultEndpointFilterInvocationContext(http),
                _ => throw new InvalidOperationException("database is down")));

        Assert.False(http.Response.Headers.ContainsKey("ETag"));
        Assert.False(http.Response.Headers.ContainsKey("Cache-Control"));
    }

    [Fact]
    public async Task Only_the_browser_may_keep_the_list_and_it_asks_before_every_use()
    {
        var cache = new LibraryListBodyCache();
        var stamp = new FakeStamp(() => "s1");
        var built = await Run(stamp, cache: cache);
        var stored = await Run(stamp, cache: cache);
        var unchanged = await Run(stamp, ifNoneMatch: built.Etag, cache: cache);

        Assert.Equal([200, 200, 304], new[] { built.Status, stored.Status, unchanged.Status });
        Assert.All([built, stored, unchanged], answer => Assert.Equal("private, no-cache", answer.CacheControl));
    }

    [Fact]
    public async Task The_same_tag_is_answered_from_the_body_it_was_sent_with()
    {
        var cache = new LibraryListBodyCache();
        var first = await Run(new FakeStamp(() => "s1"), cache: cache, handler: () => Results.Ok(new { Count = 1 }));

        var second = await Run(new FakeStamp(() => "s1"), cache: cache, handler: () => Results.Ok(new { Count = 2 }));

        Assert.True(first.HandlerRan);
        Assert.False(second.HandlerRan);
        Assert.Equal(200, second.Status);
        Assert.Equal(first.Etag, second.Etag);
        Assert.Equal("{\"count\":1}", second.Body);
        Assert.Equal(first.ContentType, second.ContentType);
    }

    [Fact]
    public async Task A_changed_stamp_builds_the_list_again()
    {
        var cache = new LibraryListBodyCache();
        await Run(new FakeStamp(() => "s1"), cache: cache, handler: () => Results.Ok(new { Count = 1 }));

        var second = await Run(new FakeStamp(() => "s2"), cache: cache, handler: () => Results.Ok(new { Count = 2 }));

        Assert.True(second.HandlerRan);
        Assert.Equal("{\"count\":2}", second.Body);
    }

    [Fact]
    public async Task Another_variant_of_the_list_is_built_for_itself()
    {
        var cache = new LibraryListBodyCache();
        await Run(new FakeStamp(() => "s1"), cache: cache, handler: () => Results.Ok(new { Count = 1 }));

        var other = await Run(
            new FakeStamp(() => "s1"), query: "?includeDeleted=true", cache: cache,
            handler: () => Results.Ok(new { Count = 2 }));

        Assert.True(other.HandlerRan);
        Assert.Equal("{\"count\":2}", other.Body);
    }

    [Fact]
    public async Task A_list_cut_short_by_a_client_that_left_is_never_kept()
    {
        var cache = new LibraryListBodyCache();
        using var client = new CancellationTokenSource();
        var http = NewContext("/songs", "", ifNoneMatch: null, new FakeStamp(() => "s1"), cache);
        http.RequestAborted = client.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new LibraryConditionalGetFilter().InvokeAsync(
                new DefaultEndpointFilterInvocationContext(http),
                _ =>
                {
                    client.Cancel();
                    return ValueTask.FromResult<object?>(Results.Ok(new { Count = 1 }));
                }));

        var next = await Run(new FakeStamp(() => "s1"), cache: cache, handler: () => Results.Ok(new { Count = 1 }));

        Assert.True(next.HandlerRan);
        Assert.Equal("{\"count\":1}", next.Body);
    }

    [Fact]
    public async Task A_response_that_is_not_the_list_is_never_kept()
    {
        var cache = new LibraryListBodyCache();
        await Run(new FakeStamp(() => "s1"), cache: cache, handler: () => Results.NotFound());

        var second = await Run(new FakeStamp(() => "s1"), cache: cache);

        Assert.True(second.HandlerRan);
        Assert.Equal(200, second.Status);
    }

    [Fact]
    public async Task Without_a_stamp_nothing_is_kept()
    {
        var cache = new LibraryListBodyCache();
        await Run(new FakeStamp(() => null), cache: cache, handler: () => Results.Ok(new { Count = 1 }));

        var second = await Run(new FakeStamp(() => null), cache: cache, handler: () => Results.Ok(new { Count = 2 }));

        Assert.True(second.HandlerRan);
        Assert.Equal("{\"count\":2}", second.Body);
    }

    [Theory]
    [InlineData("gzip, deflate, br, zstd", true)]
    [InlineData("br;q=0.5", true)]
    [InlineData("br;q=0", false)]
    [InlineData("gzip", false)]
    [InlineData(null, false)]
    public async Task The_list_goes_out_compressed_only_to_a_client_that_takes_brotli(string? acceptEncoding, bool compressed)
    {
        var cache = new LibraryListBodyCache();
        // The second is answered from the kept body, which has to serve both kinds of client.
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var http = NewContext("/songs", "", ifNoneMatch: null, new FakeStamp(() => "s1"), cache);
            if (acceptEncoding is not null)
                http.Request.Headers.AcceptEncoding = acceptEncoding;
            var result = await new LibraryConditionalGetFilter().InvokeAsync(
                new DefaultEndpointFilterInvocationContext(http),
                _ => ValueTask.FromResult<object?>(Results.Ok(new { Count = 1 })));
            await Assert.IsAssignableFrom<IResult>(result).ExecuteAsync(http);

            var sent = (MemoryStream)http.Response.Body;
            Assert.Equal(compressed ? "br" : "", http.Response.Headers.ContentEncoding.ToString());
            Assert.Equal("Accept-Encoding", http.Response.Headers.Vary.ToString());
            Assert.Equal(sent.Length, http.Response.ContentLength);
            sent.Position = 0;
            using var reader = new StreamReader(
                compressed ? new System.IO.Compression.BrotliStream(sent, System.IO.Compression.CompressionMode.Decompress) : sent);
            Assert.Equal("{\"count\":1}", await reader.ReadToEndAsync());
        }
    }

    [Fact]
    public async Task A_not_modified_answer_varies_as_the_list_it_stands_for()
    {
        var first = await Run("s1");
        var http = NewContext("/songs", "", first.Etag, new FakeStamp(() => "s1"));
        var result = await new LibraryConditionalGetFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http), _ => ValueTask.FromResult<object?>(Results.Ok()));
        await Assert.IsAssignableFrom<IResult>(result).ExecuteAsync(http);

        Assert.Equal(304, http.Response.StatusCode);
        Assert.Equal("Accept-Encoding", http.Response.Headers.Vary.ToString());
    }

    [Fact]
    public async Task Requests_for_the_same_tag_at_once_are_answered_from_one_render()
    {
        var cache = new LibraryListBodyCache();
        var finish = new TaskCompletionSource();
        var renders = 0;
        var calls = Enumerable.Range(0, 5).Select(_ => Send(cache, async () =>
        {
            var n = Interlocked.Increment(ref renders);
            await finish.Task;
            return Results.Ok(new { Count = n });
        })).ToList();
        finish.SetResult();

        Assert.All(await Task.WhenAll(calls), body => Assert.Equal("{\"count\":1}", body));
        Assert.Equal(1, renders);
    }

    [Fact]
    public async Task A_newer_tag_does_not_wait_for_the_older_render()
    {
        var cache = new LibraryListBodyCache();
        var finish = new TaskCompletionSource();
        var older = Send(cache, async () => { await finish.Task; return Results.Ok(new { Count = 1 }); }, "s1");

        Assert.Equal("{\"count\":2}", await Send(cache, () => Task.FromResult(Results.Ok(new { Count = 2 })), "s2"));

        finish.SetResult();
        Assert.Equal("{\"count\":1}", await older);
    }

    [Fact]
    public async Task When_the_client_being_rendered_for_leaves_one_of_the_others_takes_over()
    {
        var cache = new LibraryListBodyCache();
        using var client = new CancellationTokenSource();
        var renders = 0;
        var first = Send(cache, async () =>
        {
            await Task.Delay(Timeout.Infinite, client.Token);
            return Results.Ok();
        }, ct: client.Token);
        var others = Enumerable.Range(0, 3).Select(_ => Send(cache, async () =>
        {
            Interlocked.Increment(ref renders);
            await Task.Yield();
            return Results.Ok(new { Count = 1 });
        })).ToList();

        client.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.All(await Task.WhenAll(others), body => Assert.Equal("{\"count\":1}", body));
        Assert.Equal(1, renders);
    }

    [Fact]
    public async Task A_waiting_client_that_leaves_stops_only_itself()
    {
        var cache = new LibraryListBodyCache();
        using var client = new CancellationTokenSource();
        var finish = new TaskCompletionSource();
        var first = Send(cache, async () => { await finish.Task; return Results.Ok(new { Count = 1 }); });
        var leaver = Send(cache, () => Task.FromResult(Results.Ok(new { Count = 2 })), ct: client.Token);
        var stayer = Send(cache, () => Task.FromResult(Results.Ok(new { Count = 3 })));

        client.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaver);
        finish.SetResult();

        Assert.Equal("{\"count\":1}", await first);
        Assert.Equal("{\"count\":1}", await stayer);
    }

    [Fact]
    public async Task A_failed_render_fails_only_its_own_request_and_is_not_kept()
    {
        var cache = new LibraryListBodyCache();
        var fail = new TaskCompletionSource<IResult>();
        var first = Send(cache, () => fail.Task);
        var waiting = Send(cache, () => Task.FromResult(Results.Ok(new { Count = 1 })));

        fail.SetException(new InvalidOperationException("database is down"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal("{\"count\":1}", await waiting);
        Assert.Equal("{\"count\":2}", await Send(cache, () => Task.FromResult(Results.Ok(new { Count = 2 }))));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    private sealed record Call(int Status, string? Etag, bool HandlerRan, string Body, string? ContentType, string CacheControl);

    private sealed class FakeStamp(Func<string?> value) : ILibraryChangeStamp
    {
        public Task<string?> ComputeAsync(CancellationToken ct) => Task.FromResult(value());
    }

    /// <summary>One request, run up to where its handler or the render it waits for holds it.</summary>
    private static async Task<string> Send(
        LibraryListBodyCache cache, Func<Task<IResult>> handler, string stamp = "s1", CancellationToken ct = default)
    {
        var http = NewContext("/songs", "", ifNoneMatch: null, new FakeStamp(() => stamp), cache);
        http.RequestAborted = ct;
        var result = await new LibraryConditionalGetFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http), async _ => await handler());
        await Assert.IsAssignableFrom<IResult>(result).ExecuteAsync(http);
        return System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
    }

    private static Task<Call> Run(
        string stamp, string path = "/songs", string query = "", string? ifNoneMatch = null) =>
        Run(new FakeStamp(() => stamp), path, query, ifNoneMatch);

    private static async Task<Call> Run(
        ILibraryChangeStamp stamp,
        string path = "/songs",
        string query = "",
        string? ifNoneMatch = null,
        Func<IResult>? handler = null,
        LibraryListBodyCache? cache = null)
    {
        var http = NewContext(path, query, ifNoneMatch, stamp, cache);
        var handlerRan = false;

        var result = await new LibraryConditionalGetFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http),
            _ =>
            {
                handlerRan = true;
                return ValueTask.FromResult<object?>((handler ?? (() => Results.Ok(new { Count = 0 })))());
            });

        await Assert.IsAssignableFrom<IResult>(result).ExecuteAsync(http);
        var etag = http.Response.Headers.ETag.ToString();
        var body = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        return new Call(http.Response.StatusCode, etag.Length > 0 ? etag : null, handlerRan, body, http.Response.ContentType,
            http.Response.Headers.CacheControl.ToString());
    }

    private static DefaultHttpContext NewContext(
        string path, string query, string? ifNoneMatch, ILibraryChangeStamp stamp, LibraryListBodyCache? cache = null)
    {
        var services = new ServiceCollection().AddLogging().AddOptions();
        services.AddSingleton(stamp);
        if (cache is not null)
            services.AddSingleton(cache);
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        http.Request.Method = HttpMethods.Get;
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(query);
        if (ifNoneMatch is not null)
            http.Request.Headers.IfNoneMatch = ifNoneMatch;
        http.Response.Body = new MemoryStream();
        return http;
    }
}
