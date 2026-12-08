using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Auth;

internal static class CookieSecurity
{
    // The API sits behind the frontend on plain HTTP, so the request scheme says nothing about the
    // browser-facing scheme. An https public origin forces Secure; otherwise fall back to the request.
    internal static bool IsSecure(HttpContext context, IOptions<FrontendOptions>? frontend) =>
        context.Request.IsHttps
        || (frontend?.Value.PublicBaseUrl?.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase) ?? false);
}
