using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth.EndpointFilters;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Manage → Unused files: the stored files no library uses any more (<see cref="UnusedFiles"/>), for the
/// admin to delete. It spans every account, so it is admin-only and the demo may not read it.
/// </summary>
public static class UnusedFilesEndpoints
{
    public const int MaxPageSize = 200;
    public const int MaxSelection = 500;

    public static IEndpointRouteBuilder MapUnusedFilesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/unused-files", List)
            .RequireAdmin()
            .WithName("ListUnusedFiles")
            .WithTags("Storage")
            .WithSummary("Stored audio and music video files that no live library row uses.");

        app.MapPost("/api/unused-files/delete", Delete)
            .RequireAdmin()
            .WithName("DeleteUnusedFiles")
            .WithTags("Storage")
            .WithSummary("Permanently deletes the chosen files that are still unused.");

        return app;
    }

    /// <summary><paramref name="Kind"/> is "audio" or "video".</summary>
    public sealed record UnusedFileDto(
        string Kind,
        int Id,
        string? Title,
        string? Artist,
        string FileName,
        long SizeBytes,
        DateTime LastUsedAtUtc,
        string? LastOwner);

    public sealed record UnusedFilesDto(
        IReadOnlyList<UnusedFileDto> Files, int Total, long TotalBytes, int Page, int PageSize);

    /// <summary>A listed file. <paramref name="FileName"/> is the name it was listed with.</summary>
    public sealed record UnusedFileSelection(string? Kind, int Id, string? FileName);

    public sealed record DeleteUnusedFilesRequest(IReadOnlyList<UnusedFileSelection>? Files);

    /// <param name="sort">"size" (the default) or "lastUsed".</param>
    /// <param name="direction">"desc" (the default) or "asc".</param>
    internal static async Task<IResult> List(
        UnusedFiles unused, string? sort, string? direction, int? page, int? pageSize, CancellationToken ct)
    {
        var by = string.Equals(sort, "lastUsed", StringComparison.OrdinalIgnoreCase)
            ? UnusedFileSort.LastUsed
            : UnusedFileSort.Size;
        var descending = !string.Equals(direction, "asc", StringComparison.OrdinalIgnoreCase);
        var number = Math.Clamp(page ?? 1, 1, 1_000_000);
        var size = Math.Clamp(pageSize ?? 50, 1, MaxPageSize);

        var result = await unused.ListAsync(by, descending, (number - 1) * size, size, ct);
        return Results.Ok(new UnusedFilesDto(
            [.. result.Files.Select(f => new UnusedFileDto(
                f.Kind == UnusedFileKind.Audio ? "audio" : "video", f.Id, f.Title, f.Artist, f.FileName,
                f.SizeBytes, f.LastUsedAtUtc, f.LastOwner))],
            result.Total, result.TotalBytes, number, size));
    }

    internal static async Task<IResult> Delete(
        DeleteUnusedFilesRequest body, UnusedFiles unused, CancellationToken ct)
    {
        if (body.Files is not { Count: > 0 and <= MaxSelection })
            return Results.BadRequest(new { message = $"Choose between 1 and {MaxSelection} files." });

        var files = new List<UnusedFileRef>(body.Files.Count);
        foreach (var file in body.Files)
        {
            if (file.Kind is not ("audio" or "video"))
                return Results.BadRequest(new { message = "Unknown kind of file." });
            if (string.IsNullOrEmpty(file.FileName))
                return Results.BadRequest(new { message = "Name each file as it was listed. Reload the page and choose again." });
            files.Add(new UnusedFileRef(
                file.Kind == "audio" ? UnusedFileKind.Audio : UnusedFileKind.Video, file.Id, file.FileName));
        }

        return Results.Ok(await unused.DeleteAsync(files, ct));
    }
}
