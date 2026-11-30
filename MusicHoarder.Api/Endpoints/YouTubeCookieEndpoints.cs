using Microsoft.AspNetCore.Mvc;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Download.Cookies;

namespace MusicHoarder.Api.Endpoints;

public static class YouTubeCookieEndpoints
{
    public static IEndpointRouteBuilder MapYouTubeCookieEndpoints(this IEndpointRouteBuilder app)
    {
        // Instance-wide credential: admin only, and deliberately not readable by the demo account.
        var group = app.MapGroup("/api/settings/youtube-cookies").WithTags("Settings").RequireAdmin();

        group.MapGet("", async (YouTubeCookieService cookies, CancellationToken ct) =>
                Results.Ok(await cookies.GetStatusAsync(forceCheck: false, ct)))
            .WithName("GetYouTubeCookies")
            .WithSummary("Where yt-dlp's YouTube cookies come from, when they expire and which account they sign in.");

        group.MapPost("check", async (YouTubeCookieService cookies, CancellationToken ct) =>
                Results.Ok(await cookies.GetStatusAsync(forceCheck: true, ct)))
            .WithName("CheckYouTubeCookies")
            .WithSummary("Asks YouTube again whether the cookies are signed in, skipping the 15-minute cache.");

        group.MapPut("", async (YouTubeCookiesRequest request, YouTubeCookieService cookies, CancellationToken ct) =>
            {
                var result = await cookies.ReplaceAsync(request.Content, ct);
                return result.Outcome switch
                {
                    YouTubeCookieReplaceOutcome.Saved => Results.Ok(result.Status),
                    YouTubeCookieReplaceOutcome.SignedOut => Results.Json(new { message = result.Error }, statusCode: StatusCodes.Status422UnprocessableEntity),
                    _ => Results.BadRequest(new { message = result.Error }),
                };
            })
            .WithMetadata(new RequestSizeLimitAttribute(YouTubeCookieService.MaxContentChars * 2))
            .WithName("ReplaceYouTubeCookies")
            .WithSummary("Replaces the uploaded cookies after checking they are signed in. Accepts cookies.txt or a JSON export.");

        group.MapDelete("", async (YouTubeCookieService cookies, CancellationToken ct) =>
                Results.Ok(await cookies.RemoveUploadedAsync(ct)))
            .WithName("RemoveYouTubeCookies")
            .WithSummary("Removes the uploaded cookies; the configured cookies file, if any, applies again.");

        return app;
    }
}

public sealed record YouTubeCookiesRequest(string? Content);
