using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

public static class RadioEndpoints
{
    /// <summary>Ids the caller sends per request, capped so the query string stays sane.</summary>
    private const int MaxExcludedIds = 400;

    private const int DefaultLimit = 20;
    private const int MaxLimit = 50;

    public static IEndpointRouteBuilder MapRadioEndpoints(this IEndpointRouteBuilder app)
    {
        // A GET, and that is load-bearing rather than RESTful taste: MemberWriteGuardMiddleware
        // rejects every unsafe verb that is not explicitly allowlisted, and a member is exactly the
        // account this has to keep working. Reads need no allowlist entry.
        //
        // No RequireAdmin, matching the other library GETs: the demo account browses too, auth is
        // still mandatory via RequireAuthMiddleware, and every row is scoped below.
        app.MapGet("/api/radio", GetRadio)
            .WithName("GetRadio")
            .WithSummary("What to play after the queue runs dry: song ids ordered by similarity to a seed track, so playback continues instead of stopping.")
            .WithTags("Library");

        return app;
    }

    /// <summary>
    /// The playback continuation. Returns ids rather than rows because both clients already hold
    /// the whole <c>GET /songs</c> dump and join against it — the same contract
    /// <c>GET /api/albums</c> uses for its track ids, and one that cannot widen a grantee's
    /// published surface by accident.
    /// </summary>
    /// <param name="seedSongId">The track the station is built from — normally the one that just ended.</param>
    /// <param name="exclude">
    /// Comma-separated ids already queued or just played, so a station does not repeat itself.
    /// Only the first <see cref="MaxExcludedIds"/> are honoured.
    /// </param>
    /// <param name="limit">How many ids to return (1..<see cref="MaxLimit"/>).</param>
    internal static async Task<IResult> GetRadio(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CancellationToken ct,
        int seedSongId,
        string? exclude = null,
        int limit = DefaultLimit,
        HttpContext? http = null,
        ILibraryChangeStamp? changeStamp = null,
        OwnLibraryCache? ownLibraries = null)
    {
        limit = Math.Clamp(limit, 1, MaxLimit);

        var scope = await scopeResolver.ResolveAsync(db, ct);

        var candidates = new List<RadioTrackRow>();
        candidates.AddRange(OwnRows(await OwnLibraryAsync()));
        candidates.AddRange(await SharedSongProjection.BuildRadioRowsAsync(
            db, scope, scope.Slices[0].GrantorUserId, ct));

        // The seed is taken from the candidate list rather than looked up separately, so a seed the
        // caller only holds through a grant is read through the shared surface too. A seed they may
        // not read is indistinguishable from one that does not exist — song ids must not enumerate.
        var seed = candidates.FirstOrDefault(c => c.Id == seedSongId);
        if (seed is null)
            return Results.NotFound(new { error = "Song not found." });

        var excluded = ParseExcluded(exclude);
        var songIds = RadioRanker.Rank(seed, candidates, excluded, limit, DateTime.UtcNow);

        return Results.Ok(new { SeedSongId = seedSongId, Count = songIds.Count, SongIds = songIds });

        // The library both lists hold, so a station costs reading only what changed since. The stamp
        // says whether it still stands; without one it is read whole.
        async Task<OwnLibrary> OwnLibraryAsync()
        {
            if (http is not null && changeStamp is not null && await changeStamp.ComputeAsync(ct) is { } stamp)
                http.Features.Set(new LibraryStampFeature(stamp));
            return await OwnLibraryCache.ReadAsync(ownLibraries, http, db, scope, ct);
        }
    }

    private static HashSet<int> ParseExcluded(string? exclude)
    {
        var ids = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(exclude)) return ids;

        foreach (var part in exclude.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ids.Count >= MaxExcludedIds) break;
            if (int.TryParse(part, out var id)) ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// The caller's own rows. Duplicates are dropped — a confirmed duplicate is the same recording
    /// the keeper already offers, and a station that plays both sounds broken.
    /// </summary>
    private static IEnumerable<RadioTrackRow> OwnRows(OwnLibrary library) =>
        library.Songs
            .Select(song => song.Columns)
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate)
            .Select(s => new RadioTrackRow(
                s.Id,
                s.Artist,
                s.AlbumArtist,
                s.Artists,
                s.ArtistMusicBrainzIds,
                s.Album,
                s.Genre,
                s.Label,
                s.Year,
                s.MeasuredDurationSeconds,
                s.PlayCount,
                s.LikedAtUtc,
                s.LastPlayedAtUtc,
                s.IsBuilt));
}
