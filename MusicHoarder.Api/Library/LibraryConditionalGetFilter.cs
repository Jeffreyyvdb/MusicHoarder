using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Conditional GET for the two library lists. Both are re-asked for on most page visits and by
/// every refresh, and the answer is usually the one the client already holds: thousands of rows
/// read, serialised and sent again to say that nothing changed. With this a client that sends back
/// the <c>ETag</c> it was given gets <c>304 Not Modified</c> and no body, for the price of
/// <see cref="ILibraryChangeStamp"/> instead of the list.
///
/// <para>
/// The tag is the caller's change stamp folded with the path and query string, so one account's
/// tag never matches another's and <c>?includeDeleted=true</c> never matches the default list. It is
/// a weak tag: the same list goes out compressed or not, as the client asks. The stamp is read
/// from the database on every request, so a write, a revoked grant or a different account takes
/// effect on the next one. The body sent under a tag is kept in <see cref="LibraryListBodyCache"/>
/// and sent again for that same tag instead of building the list a second time, so a client that
/// sends no <c>If-None-Match</c> (any cold start) gets the same 200 and body, built once.
/// </para>
/// </summary>
public sealed class LibraryConditionalGetFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;

        // Read BEFORE the handler runs its own queries, never after. A write that lands in between
        // then leaves the client with a tag older than the rows it was sent, which costs it one
        // download it did not need. The other order would hand out a tag newer than the rows, and
        // the next request would be told those stale rows are current.
        var stamp = await http.RequestServices.GetRequiredService<ILibraryChangeStamp>()
            .ComputeAsync(http.RequestAborted);
        if (stamp is null)
            return await next(context);

        var etag = EtagFor(stamp, http.Request);
        if (IsHeldByClient(http.Request, etag))
        {
            SetValidator(http.Response, etag);
            http.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        http.Features.Set(new LibraryStampFeature(stamp));
        var cache = http.RequestServices.GetService<LibraryListBodyCache>();
        object? result = null;
        if (cache is null)
        {
            result = await next(context);
            if (IsList(result))
                SetValidator(http.Response, etag);
            return result;
        }

        var caller = http.RequestServices.GetService<Auth.ICurrentUserAccessor>()?.UserId ?? Guid.Empty;
        var variant = $"{http.Request.PathBase}{http.Request.Path}{http.Request.QueryString}";
        var body = await cache.GetOrRenderAsync(caller, variant, etag, async () =>
        {
            result = await next(context);
            return IsList(result) ? await RenderAsync((IResult)result!, http) : null;
        }, http.RequestAborted);
        if (body is null)
            return result;

        SetValidator(http.Response, etag);
        return new StoredBodyResult(body);
    }

    /// <summary>Anything else the handler answers, a failure above all, must not go out carrying a tag.</summary>
    private static bool IsList(object? result) =>
        result is IResult and IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK };

    /// <summary>
    /// The browser may keep the list, but has to ask before every use: the next request can come from
    /// another account on the same browser. A proxy in between may not keep it at all.
    /// </summary>
    private static void SetValidator(HttpResponse response, EntityTagHeaderValue etag)
    {
        response.Headers.ETag = etag.ToString();
        response.Headers.CacheControl = "private, no-cache";
    }

    /// <summary>
    /// Writes the handler's result into memory instead of the response, so the bytes can be kept.
    /// It runs against the real context, so the serializer settings and content type are exactly
    /// what the handler's own result would have sent.
    /// </summary>
    private static async Task<LibraryListBodyCache.Body> RenderAsync(IResult result, HttpContext http)
    {
        var original = http.Response.Body;
        using var buffer = new LibraryListBodyCache.Compressor();
        http.Response.Body = buffer;
        try
        {
            await result.ExecuteAsync(http);
        }
        finally
        {
            http.Response.Body = original;
        }

        // The JSON writer swallows the cancellation when the client leaves, so an empty or cut-off
        // buffer looks like a finished one. Kept, it would be sent as the caller's library until the next change.
        http.RequestAborted.ThrowIfCancellationRequested();

        return buffer.Finish(http.Response.ContentType);
    }

    private sealed class StoredBodyResult(LibraryListBodyCache.Body body) : IResult, IStatusCodeHttpResult, IContentTypeHttpResult
    {
        public int? StatusCode => StatusCodes.Status200OK;
        public string? ContentType => body.ContentType;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = body.ContentType;
            response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
            if (TakesBrotli(httpContext.Request))
            {
                response.Headers.ContentEncoding = "br";
                response.ContentLength = body.Brotli.Length;
                await response.Body.WriteAsync(body.Brotli, httpContext.RequestAborted);
                return;
            }

            response.ContentLength = body.PlainLength;
            await using var plain = new BrotliStream(new MemoryStream(body.Brotli), CompressionMode.Decompress);
            await plain.CopyToAsync(response.Body, httpContext.RequestAborted);
        }
    }

    /// <summary>Every browser names it. A client that only takes gzip is left to the proxy, as before.</summary>
    private static bool TakesBrotli(HttpRequest request)
    {
        foreach (var accepted in request.GetTypedHeaders().AcceptEncoding)
        {
            if (accepted.Value.Equals("br", StringComparison.OrdinalIgnoreCase))
                return accepted.Quality is null or > 0;
        }

        return false;
    }

    /// <summary>
    /// The path and the query string as sent are part of the tag, so each variant of a list has its
    /// own. A parameter the handler ignores only splits one variant into two, which is harmless.
    /// </summary>
    internal static EntityTagHeaderValue EtagFor(string stamp, HttpRequest request)
    {
        var variant = $"{stamp}\n{request.PathBase}{request.Path}\n{request.QueryString}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(variant));
        return new EntityTagHeaderValue($"\"{WebEncoders.Base64UrlEncode(hash)}\"", isWeak: true);
    }

    /// <summary>
    /// Whether <c>If-None-Match</c> names this exact tag. <c>*</c> is not taken as a match: it says
    /// the client holds <i>a</i> copy, not which one, and answering it with a 304 would vouch for
    /// rows this request never looked at.
    /// </summary>
    private static bool IsHeldByClient(HttpRequest request, EntityTagHeaderValue etag)
    {
        foreach (var candidate in request.GetTypedHeaders().IfNoneMatch)
        {
            if (candidate.Compare(etag, useStrongComparison: false))
                return true;
        }

        return false;
    }
}

public static class LibraryConditionalGetExtensions
{
    /// <summary>
    /// Answer this route with <c>304 Not Modified</c> when the caller's library has not changed
    /// since the <c>ETag</c> they send back. Only for handlers whose every input
    /// <see cref="LibraryChangeStamp"/> covers — see the list there before adding a route.
    /// </summary>
    public static RouteHandlerBuilder WithLibraryChangeEtag(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter<LibraryConditionalGetFilter>();
}
