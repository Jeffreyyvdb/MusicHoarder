namespace MusicHoarder.Api.Endpoints;

internal static class FrontendUrlResolver
{
    /// <summary>
    /// Trims a configured public base URL and drops a trailing slash. Empty when the value is
    /// missing or whitespace. Shared so OAuth callbacks, magic links, and VAPID subjects agree.
    /// Never fall back to request headers: Origin, Referer and Host are chosen by the caller, and this
    /// base goes into emailed sign-in and invite links. Those callers answer an empty result with
    /// 500 frontend_base_url_not_configured.
    /// </summary>
    internal static string NormalizePublicBaseUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ? string.Empty : url.Trim().TrimEnd('/');
}
