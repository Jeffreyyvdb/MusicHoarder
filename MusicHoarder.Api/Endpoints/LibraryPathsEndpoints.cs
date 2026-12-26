using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Endpoints;

public static class LibraryPathsEndpoints
{
    public static IEndpointRouteBuilder MapLibraryPathsEndpoints(this IEndpointRouteBuilder app)
    {
        // Admin-only: demo and non-admin accounts must never inspect host filesystem paths.
        var group = app.MapGroup("/api/settings/paths").WithTags("Settings").RequireAdmin();

        group.MapGet("/browse", (string? path, LibraryPathBrowser browser) =>
            {
                var result = browser.Browse(path);
                return result.Response is not null
                    ? Results.Ok(result.Response)
                    : Results.BadRequest(new { message = result.Error ?? "Could not browse directory." });
            })
            .WithName("BrowseLibraryPaths")
            .WithSummary("Lists safe subdirectories for the admin setup wizard and settings folder picker.");

        group.MapPost("/preflight", async (
                LibraryPathsPreflightRequest? request,
                LibraryPathBrowser browser,
                CancellationToken ct) =>
            {
                var report = await browser.PreflightAsync(request, ct);
                return Results.Ok(report);
            })
            .WithName("PreflightLibraryPaths")
            .WithSummary("Runs live existence, read/write, overlap, and bounded sample audio checks for library directories.");

        return app;
    }
}
