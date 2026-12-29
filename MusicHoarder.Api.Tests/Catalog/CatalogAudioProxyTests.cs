using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Endpoints;

namespace MusicHoarder.Api.Tests.Catalog;

public class CatalogAudioProxyTests
{
    private static Task<IResult> Stream(HttpContext context, ICatalogAudioResolver resolver, FakeHandler handler) =>
        CatalogEndpoints.StreamFull("42", context, resolver, FakeHandler.Client(handler),
            NullLogger<CatalogAudioResolver>.Instance, default);

    private static HttpResponseMessage Partial(byte[] body, string contentRange)
    {
        var response = CatalogTestData.Response(HttpStatusCode.PartialContent, body);
        response.Content.Headers.ContentRange = ContentRangeHeaderValue.Parse(contentRange);
        response.Headers.AcceptRanges.Add("bytes");
        return response;
    }

    [Fact]
    public async Task ForwardsTheClientsRange_AndPassesA206Through_WithItsHeaders()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ => Partial([9, 8, 7], "bytes 100-102/5000"));
        var context = CatalogTestData.ContextWithBody("bytes=100-102");

        await Stream(context, resolver, handler);

        Assert.Equal("bytes=100-102", handler.Requests.Single().Headers.GetValues("Range").Single());
        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        Assert.Equal("audio/mp4", context.Response.ContentType);
        Assert.Equal(3, context.Response.ContentLength);
        Assert.Equal("bytes 100-102/5000", context.Response.Headers.ContentRange.ToString());
        Assert.Equal("bytes", context.Response.Headers.AcceptRanges.ToString());
        Assert.Equal(new byte[] { 9, 8, 7 }, CatalogTestData.BodyOf(context));
    }

    [Fact]
    public async Task ARequestWithoutRange_SendsNone_AndStreamsTheWholeBodyAs200()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ => CatalogTestData.Response(HttpStatusCode.OK, [1, 2, 3, 4, 5]));
        var context = CatalogTestData.ContextWithBody();

        await Stream(context, resolver, handler);

        Assert.False(handler.Requests.Single().Headers.Contains("Range"));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("bytes", context.Response.Headers.AcceptRanges.ToString());
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, CatalogTestData.BodyOf(context));
    }

    [Fact]
    public async Task GooglevideoTimingOut_Answers502_NotAnUnhandledError()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ => throw new TaskCanceledException("no headers in time"));
        var context = CatalogTestData.ContextWithBody();

        var result = await Stream(context, resolver, handler);

        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task AStreamThatFailsBeforeTheFirstByte_Answers502_WithoutTheAudiosHeaders()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new FailingStream()) };
            response.Content.Headers.ContentLength = 5000;
            response.Content.Headers.ContentRange = ContentRangeHeaderValue.Parse("bytes 0-4999/9000");
            return response;
        });
        var context = CatalogTestData.ContextWithBody("bytes=0-4999");

        var result = await Stream(context, resolver, handler);

        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Null(context.Response.ContentLength);
        Assert.Equal(0, context.Response.Headers.ContentRange.Count);
    }

    [Fact]
    public async Task AStreamThatGoesSilent_IsGivenUp_AfterWhatItSent()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(new byte[] { 1, 2, 3 });
        using var received = new MemoryStream();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogAudioProxy.CopyAsync(pipe.Reader.AsStream(), received, TimeSpan.FromMilliseconds(50), default)
                .WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(new byte[] { 1, 2, 3 }, received.ToArray());
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AnUnsatisfiableRange_PassesThroughAs416()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ => CatalogTestData.Response(HttpStatusCode.RequestedRangeNotSatisfiable, []));
        var context = CatalogTestData.ContextWithBody("bytes=99999-");

        await Stream(context, resolver, handler);

        Assert.Equal(StatusCodes.Status416RangeNotSatisfiable, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task AnExpiredUrl_IsDropped_AndResolvedOnceMore(HttpStatusCode stale)
    {
        var resolver = new FakeResolver(n => CatalogTestData.Audio(host: $"rr{n + 1}.googlevideo.com"));
        var handler = new FakeHandler(request => request.RequestUri!.Host.StartsWith("rr1", StringComparison.Ordinal)
            ? CatalogTestData.Response(stale)
            : CatalogTestData.Response(HttpStatusCode.OK, [5, 5]));
        var context = CatalogTestData.ContextWithBody();

        await Stream(context, resolver, handler);

        Assert.Equal(1, resolver.Invalidations);
        Assert.Equal(2, resolver.Resolves);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(new byte[] { 5, 5 }, CatalogTestData.BodyOf(context));
    }

    [Fact]
    public async Task AUrlThatIsNotValidYet_IsWaitedFor_NotReplaced()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio() with { AvailableAt = DateTimeOffset.UtcNow.AddSeconds(10) });
        var asked = 0;
        var handler = new FakeHandler(_ => ++asked < 3
            ? CatalogTestData.Response(HttpStatusCode.Forbidden)
            : CatalogTestData.Response(HttpStatusCode.OK, [5, 5]));
        var context = CatalogTestData.ContextWithBody();

        await Stream(context, resolver, handler);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(1, resolver.Resolves);
        Assert.Equal(0, resolver.Invalidations);
    }

    [Fact]
    public async Task AnEarlyQuestion_AnsweredAfterTheUrlStartedWorking_IsAskedAgain_NotReplaced()
    {
        var availableAt = DateTimeOffset.UtcNow.AddSeconds(1);
        var resolver = new FakeResolver(_ => CatalogTestData.Audio() with { AvailableAt = availableAt });
        var asked = 0;
        var handler = new FakeHandler(_ =>
        {
            if (++asked > 1)
                return CatalogTestData.Response(HttpStatusCode.OK, [5, 5]);
            SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > availableAt);
            return CatalogTestData.Response(HttpStatusCode.Forbidden);
        });
        var context = CatalogTestData.ContextWithBody();

        await Stream(context, resolver, handler);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal((1, 0), (resolver.Resolves, resolver.Invalidations));
    }

    [Theory]
    [InlineData("https://rr1.googlevideo.com/videoplayback?x=1\n1798322546\n", 1798322546L)]
    [InlineData("https://rr1.googlevideo.com/videoplayback?x=1\nNA\n", null)]
    [InlineData("", null)]
    public void ReadsWhenTheUrlStartsWorking(string stdout, long? expected) =>
        Assert.Equal(expected, YtDlpAudioLocator.AvailableAtOf(stdout)?.ToUnixTimeSeconds());

    [Fact]
    public async Task AUrlThatIsStillRefused_AfterTheRetry_Answers502_AndTriesNoThird()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ => CatalogTestData.Response(HttpStatusCode.Forbidden));

        var result = await Stream(CatalogTestData.ContextWithBody(), resolver, handler);

        Assert.Equal(StatusCodes.Status502BadGateway, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AnUpstreamServerError_Answers502()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ => CatalogTestData.Response(HttpStatusCode.InternalServerError));

        var result = await Stream(CatalogTestData.ContextWithBody(), resolver, handler);

        Assert.Equal(StatusCodes.Status502BadGateway, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(0, resolver.Invalidations);
    }

    [Theory]
    [InlineData("rr1.example.com")]
    [InlineData("googlevideo.com.evil.example")]
    [InlineData("169.254.169.254")]
    public async Task AResolvedUrlOutsideGooglevideo_IsNeverFetched(string host)
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio(host: host));
        var handler = new FakeHandler(_ => CatalogTestData.Response(HttpStatusCode.OK, [1]));

        var result = await Stream(CatalogTestData.ContextWithBody(), resolver, handler);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ANonNumericId_Answers400_BeforeResolving()
    {
        var resolver = new FakeResolver(_ => CatalogTestData.Audio());
        var handler = new FakeHandler(_ => CatalogTestData.Response(HttpStatusCode.OK, [1]));

        var result = await CatalogEndpoints.StreamFull("../x", CatalogTestData.ContextWithBody(), resolver,
            FakeHandler.Client(handler), NullLogger<CatalogAudioResolver>.Instance, default);

        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(0, resolver.Resolves);
    }

    [Fact]
    public async Task AResolveFailure_IsMappedLikeTheResolveRoute()
    {
        var resolver = new FakeResolver(_ => throw new CatalogResolveException(CatalogResolveFailure.NotFound, "nothing"));
        var handler = new FakeHandler(_ => CatalogTestData.Response(HttpStatusCode.OK, [1]));

        var result = await Stream(CatalogTestData.ContextWithBody(), resolver, handler);

        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
    }
}
