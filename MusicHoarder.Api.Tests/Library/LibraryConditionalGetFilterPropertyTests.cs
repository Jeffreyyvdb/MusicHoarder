using CsCheck;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryConditionalGetFilterPropertyTests
{
    private sealed record Request(string Stamp, string Path, string Query);

    private static readonly Gen<Request> AnyRequest = Gen.Select(
        Gen.OneOf("s1", "s2", "s3"),
        Gen.OneOf("/songs", "/api/albums"),
        Gen.OneOf("", "?includeDeleted=false", "?builtOnly=false"),
        (stamp, path, query) => new Request(stamp, path, query));

    [Fact]
    [Trait("Regression", "a96e0705")]
    public Task A_list_is_answered_not_modified_exactly_when_the_client_holds_the_tag_of_this_stamp_path_and_query() =>
        Gen.Select(AnyRequest, AnyRequest).SampleAsync(async (earlier, now) =>
        {
            var (_, tag) = await SendAsync(earlier, ifNoneMatch: null);
            Assert.NotNull(tag);

            var (status, _) = await SendAsync(now, ifNoneMatch: tag);

            Assert.Equal(earlier == now ? StatusCodes.Status304NotModified : StatusCodes.Status200OK, status);
        });

    private static async Task<(int Status, string? ETag)> SendAsync(Request request, string? ifNoneMatch)
    {
        var services = new ServiceCollection()
            .AddSingleton<ILibraryChangeStamp>(new FixedStamp(request.Stamp))
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = "GET";
        http.Request.Path = request.Path;
        http.Request.QueryString = new QueryString(request.Query);
        if (ifNoneMatch is not null)
            http.Request.Headers.IfNoneMatch = ifNoneMatch;

        var result = await new LibraryConditionalGetFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http),
            _ => ValueTask.FromResult<object?>(Results.Ok("the list")));

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 0;
        return (status, http.Response.Headers.ETag.ToString() is { Length: > 0 } etag ? etag : null);
    }

    private sealed class FixedStamp(string stamp) : ILibraryChangeStamp
    {
        public Task<string?> ComputeAsync(CancellationToken ct) => Task.FromResult<string?>(stamp);
    }
}
