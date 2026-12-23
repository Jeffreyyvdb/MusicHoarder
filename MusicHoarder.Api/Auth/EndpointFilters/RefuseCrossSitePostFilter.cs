namespace MusicHoarder.Api.Auth.EndpointFilters;

/// <summary>
/// Accepts a POST to the sign-in routes only from the app's own pages. The app sends JSON or no body,
/// so a form content type is refused, as is a request the browser marks as cross-site. Browsers send
/// no Sec-Fetch-Site on plain-http hosts, which is why both are checked.
/// </summary>
public sealed class RefuseCrossSitePostFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        if (HttpMethods.IsPost(request.Method) && (IsForm(request.ContentType) || IsCrossSite(request)))
            return Results.Json(new { error = "cross_site_request" }, statusCode: StatusCodes.Status403Forbidden);

        return await next(context);
    }

    private static bool IsCrossSite(HttpRequest request) =>
        string.Equals(request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase);

    private static bool IsForm(string? contentType)
    {
        var type = contentType?.Split(';')[0].Trim();
        return string.Equals(type, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "text/plain", StringComparison.OrdinalIgnoreCase);
    }
}
