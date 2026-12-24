using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Reports of wrong downloads (<see cref="SongReport"/>): made from a track's menu, which usually also
/// removes the track and can ask for another copy. Anybody reports songs of their own library; what
/// removal does to the file is <see cref="SongReportService"/>'s to decide. The list is Manage → Reported
/// downloads, admin-only evidence for improving how downloads are found. It holds the caller's own rows
/// through the per-user query filter, so the demo may read it.
/// </summary>
public static class SongReportsEndpoints
{
    public static IEndpointRouteBuilder MapSongReportsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/songs/{id:int}/report", Report)
            .WithName("ReportSong")
            .WithTags("Tracks")
            .WithSummary("Reports a downloaded track as wrong and, by default, removes it from the library. With replace it is also requested again, from another source.");

        app.MapGet("/api/song-reports", List)
            .RequireAdmin()
            .AllowDemoRead()
            .WithName("ListSongReports")
            .WithTags("Tracks")
            .WithSummary("Reported downloads, newest first: what was asked for, what arrived, and from where.");

        return app;
    }

    /// <summary><paramref name="Reason"/> is a <see cref="SongReportReason"/> name ("WrongSong", "WrongVersion", …).</summary>
    /// <param name="Replace">Remove the track and request it again. Takes <see cref="Capability.DownloadMusic"/>.</param>
    public sealed record ReportSongRequest(string? Reason, string? Note, bool? Remove, bool? Replace = null);

    public sealed record SongReportDto(
        int Id,
        int? SongId,
        string Reason,
        string? Note,
        string? Title,
        string? Artist,
        string? Album,
        int? DurationMs,
        string? FileName,
        string? MatchedBy,
        double? MatchConfidence,
        int? WishlistItemId,
        string? Origin,
        string? RequestedTitle,
        string? RequestedArtist,
        string? RequestedAlbum,
        int? RequestedDurationMs,
        string? SpotifyTrackId,
        string? DeezerTrackId,
        string? Isrc,
        string? DownloadProvider,
        string? DownloadedSourceId,
        string? SourceUrl,
        DateTime? RemovedAtUtc,
        DateTime CreatedAtUtc,
        int? ReplacementItemId = null)
    {
        /// <summary>
        /// The report for a caller who may not see the host (<see cref="Sharing.HostDetails"/>): neither the
        /// file nor where it came from, which for a reused file is another account's download.
        /// </summary>
        public SongReportDto WithoutHostDetails() => this with
        {
            FileName = null,
            DownloadProvider = null,
            DownloadedSourceId = null,
        };
    }

    internal static async Task<IResult> Report(
        int id,
        ReportSongRequest body,
        SongReportService reports,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        if (!Enum.TryParse<SongReportReason>(body.Reason, ignoreCase: true, out var reason)
            || !Enum.IsDefined(reason) || int.TryParse(body.Reason, out _))
            return Results.BadRequest(new { message = "Unknown reason." });
        if (body.Note is { Length: > 1000 })
            return Results.BadRequest(new { message = "The note is limited to 1000 characters." });

        var replace = body.Replace ?? false;
        if (replace)
        {
            if (body.Remove == false)
                return Results.BadRequest(new { message = "Another copy replaces the track, so it cannot also stay." });
            if (currentUser.User?.Can(Capability.DownloadMusic) != true)
                return Results.Json(
                    new { error = "capability_required", capability = nameof(Capability.DownloadMusic) },
                    statusCode: StatusCodes.Status403Forbidden);
            if (!MemberRequests.CanBeStored(options.Value.StorageMode, currentUser.UserId))
                return MemberRequests.StorageRefusal();
            if (!options.Value.EnableWishlistDownloads || string.IsNullOrWhiteSpace(options.Value.DownloadDirectory))
                return Results.Conflict(new { error = "downloads_disabled", message = "Downloads are disabled on this server." });
        }

        var result = replace
            ? await reports.ReplaceAsync(QuotaHolder.Of(currentUser), id, reason, body.Note, ct)
            : await reports.ReportAsync(currentUser.UserId, id, reason, body.Note, body.Remove ?? true, ct);
        if (result.ReplacementItemId is not null)
            DownloadKick.For(jobManager, currentUser.UserId, out _);

        return result.Outcome switch
        {
            SongReportOutcome.Reported => Results.Ok(DtoFor(result, currentUser.User)),
            SongReportOutcome.QuotaFull => MemberQuotas.RequestRefusal(result.Room!.Value),
            SongReportOutcome.NotFound => Results.NotFound(new { message = result.Message }),
            SongReportOutcome.NotRemovable => Results.Conflict(new { message = result.Message }),
            _ => Results.Problem(result.Message, statusCode: StatusCodes.Status500InternalServerError),
        };
    }

    private static SongReportDto DtoFor(SongReportResult result, CurrentUser? caller)
    {
        var dto = ToDto(result.Report!) with { ReplacementItemId = result.ReplacementItemId };
        return HostDetails.VisibleTo(caller) ? dto : dto.WithoutHostDetails();
    }

    internal static async Task<IResult> List(MusicHoarderDbContext db, int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 200, 1, 1000);
        var rows = await db.SongReports
            .AsNoTracking()
            .OrderByDescending(r => r.CreatedAtUtc)
            .ThenByDescending(r => r.Id)
            .Take(take)
            .ToListAsync(ct);
        return Results.Ok(rows.Select(ToDto));
    }

    internal static SongReportDto ToDto(SongReport r) => new(
        r.Id, r.SongId, r.Reason.ToString(), r.Note,
        r.Title, r.Artist, r.Album, r.DurationMs, r.FileName, r.MatchedBy, r.MatchConfidence,
        r.WishlistItemId, r.Origin?.ToString(),
        r.RequestedTitle, r.RequestedArtist, r.RequestedAlbum, r.RequestedDurationMs,
        r.SpotifyTrackId, r.DeezerTrackId, r.Isrc,
        r.DownloadProvider, r.DownloadedSourceId, r.SourceUrl,
        r.RemovedAtUtc, r.CreatedAtUtc);
}
