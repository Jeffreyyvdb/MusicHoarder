using MusicHoarder.Api.Auth;

namespace MusicHoarder.Api.Subsonic;

/// <summary>
/// Authenticates <c>/rest/*</c> OpenSubsonic requests using per-user app tokens, populates
/// <see cref="ICurrentUserAccessor"/> so EF Core tenancy filters and
/// <see cref="Sharing.ILibraryScopeResolver"/> apply automatically, and enforces demo read-only
/// and member capability checks even when mutations arrive over HTTP GET.
/// </summary>
public sealed class SubsonicAuthEndpointFilter : IEndpointFilter
{
    private static readonly HashSet<string> WriteMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "star",
        "unstar",
        "scrobble",
        "createPlaylist",
        "updatePlaylist",
        "deletePlaylist",
    };

    private static readonly HashSet<string> ListeningWriteMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "star",
        "unstar",
        "scrobble",
    };

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var ct = http.RequestAborted;
        var req = await SubsonicRequest.ParseAsync(http.Request, ct);

        var tokenService = http.RequestServices.GetRequiredService<ISubsonicTokenService>();
        var user = await tokenService.AuthenticateAsync(req, ct);
        if (user is null)
            return SubsonicResponseWriter.Error(req, SubsonicErrorCodes.WrongCredentials, "Wrong username or password.");

        // Populate ICurrentUserAccessor so EF Core global query filters and ILibraryScopeResolver
        // scope every subsequent query to the authenticated Subsonic account.
        http.Items[HttpContextCurrentUserAccessor.HttpContextItemKey] = user;

        var rawMethod = http.Request.RouteValues["method"]?.ToString() ?? string.Empty;
        var method = NormalizeMethodName(rawMethod);

        if (WriteMethods.Contains(method))
        {
            if (user.IsDemo)
            {
                return SubsonicResponseWriter.Error(
                    req,
                    SubsonicErrorCodes.NotAuthorized,
                    "Demo accounts are read-only.");
            }

            if (user.IsMember && ListeningWriteMethods.Contains(method) && !user.Can(Capability.TrackListening))
            {
                return SubsonicResponseWriter.Error(
                    req,
                    SubsonicErrorCodes.NotAuthorized,
                    "User is not authorized for the given operation.");
            }
        }

        return await next(context);
    }

    internal static string NormalizeMethodName(string rawMethod)
    {
        var trimmed = rawMethod.Trim();
        if (trimmed.EndsWith(".view", StringComparison.OrdinalIgnoreCase))
            return trimmed[..^5];
        return trimmed;
    }
}
