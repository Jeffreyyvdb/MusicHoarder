using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

public record AlbumMergeRequest(string Artist, string KeepAlbum, string MergeAlbum);

public record AlbumDismissRequest(string Artist, string AlbumA, string AlbumB);

/// <summary>
/// Album-level dedup for pairs <c>AlbumGroupKey</c> keeps apart ("The Blueprint 3" vs
/// "Blueprint 3"). Merging rewrites the merge-side titles to the kept spelling; once both halves
/// share one group key, the existing reconciler/split-heal converges year/release-id/album-artist —
/// no identity logic is duplicated here.
/// </summary>
public static class AlbumDedupEndpoints
{
    public static IEndpointRouteBuilder MapAlbumDedupEndpoints(this IEndpointRouteBuilder app)
    {
        // Scoped to the caller's own songs and dismissals by id, so the demo account may read it.
        // (The Album names page's other half, the split-album dry run, spans every account and
        // stays admin-only.)
        app.MapGet("/api/library/albums/duplicates", Detect)
            .WithName("GetAlbumDuplicates")
            .WithSummary("Near-duplicate album pairs under one artist that the exact grouping key misses (leading-\"the\", \"&\" vs \"and\", near-miss spellings).")
            .WithTags("Library").RequireAdmin().AllowDemoRead();

        app.MapPost("/api/library/albums/merge", Merge)
            .WithName("MergeAlbums")
            .WithSummary("Rewrite one album spelling onto the other so both halves share a grouping key; built tracks re-queue for re-tag and the identity heal converges the rest.")
            .WithTags("Library").RequireAdmin()
            .SettlesInboxNameSuggestions(c => c.Argument<AlbumMergeRequest>() is { } r ? new InboxNameDecision.AlbumTitles(r.Artist, r.KeepAlbum, r.MergeAlbum) : null);

        app.MapPost("/api/library/albums/dismiss", Dismiss)
            .WithName("DismissAlbumDuplicates")
            .WithSummary("Mark two album titles as NOT the same album; the decision persists across detections.")
            .WithTags("Library").RequireAdmin()
            .SettlesInboxNameSuggestions(c => c.Argument<AlbumDismissRequest>() is { } r ? new InboxNameDecision.AlbumTitles(r.Artist, r.AlbumA, r.AlbumB) : null);

        return app;
    }

    internal static async Task<IResult> Detect(
        [FromServices] InboxNameSuggestionRefresher suggestions, ICurrentUserAccessor currentUser, CancellationToken ct)
    {
        var pairs = await suggestions.ReadAlbumPairsAsync(currentUser.UserId, ct);
        return Results.Ok(new { count = pairs.Count, pairs });
    }

    internal static async Task<IResult> Merge(
        AlbumMergeRequest request, MusicHoarderDbContext db, JobManager jobManager, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Artist)
            || string.IsNullOrWhiteSpace(request.KeepAlbum)
            || string.IsNullOrWhiteSpace(request.MergeAlbum))
            return Results.BadRequest(new { message = "artist, keepAlbum and mergeAlbum are required." });

        var keepAlbum = request.KeepAlbum.Trim();
        var artistKey = AlbumGroupKey.ComputeArtistKey(request.Artist);
        var mergeKey = AlbumGroupKey.ComputeAlbumKey(request.MergeAlbum);
        if (mergeKey == AlbumGroupKey.ComputeAlbumKey(keepAlbum))
            return Results.BadRequest(new { message = "keepAlbum and mergeAlbum already share one grouping key — nothing to merge." });

        // The per-user query filter scopes this to the caller's library. Phase 1 narrows by
        // NormalizedAlbumKey in SQL (never NormalizedArtistKey: AlbumGroupKey folds collaborators
        // and compilations) over a lightweight untracked projection; phase 2 loads tracked entities
        // only for the matched IDs.
        var normalizedMergeAlbum = TitleNormalizer.NormalizeForSearch(request.MergeAlbum);
        var candidates = await db.Songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate)
            .Where(s => s.Album != null && s.Album != "" && s.NormalizedAlbumKey == normalizedMergeAlbum)
            .Select(s => new { s.Id, s.OwnerUserId, s.Album, s.AlbumArtist, s.Artist, s.IsCompilation })
            .ToListAsync(ct);
        var matchedIds = candidates
            .Where(s => AlbumGroupKey.For(s.OwnerUserId, s.Album, s.AlbumArtist, s.Artist, s.IsCompilation) is { } key
                && key.ArtistKey == artistKey
                && key.AlbumKey == mergeKey)
            .Select(s => s.Id)
            .ToList();

        if (matchedIds.Count == 0)
            return Results.NotFound(new { message = $"No songs found for album '{request.MergeAlbum}' by '{request.Artist}'." });

        var songs = await db.Songs
            .Where(s => matchedIds.Contains(s.Id))
            .ToListAsync(ct);

        if (songs.Count == 0)
            return Results.NotFound(new { message = $"No songs found for album '{request.MergeAlbum}' by '{request.Artist}'." });

        var now = DateTime.UtcNow;
        var requeued = 0;
        foreach (var song in songs)
        {
            if (string.Equals(song.Album, keepAlbum, StringComparison.Ordinal))
                continue;

            song.CaptureOriginalMetadata();
            SongChangeAudit.Record(
                db, SongChangeAudit.AlbumMerge, now, song.Id, nameof(SongMetadata.Album), song.Album, keepAlbum);
            song.Album = keepAlbum;

            // Re-tag/relocate built files under the kept album (see ArtistCreditHealer for the
            // RequeueForRetag semantics).
            if (song.LibraryBuildStatus == LibraryBuildStatus.Done)
            {
                song.RequeueForRetag();
                requeued++;
            }
        }

        await db.SaveChangesAsync(ct);

        // Wake the builder; a 409 from an already-running build isn't an error.
        jobManager.TryStartJob(JobType.Build, out var jobId, out _);

        return Results.Ok(new
        {
            artist = request.Artist,
            keepAlbum,
            mergedAlbum = request.MergeAlbum,
            songsUpdated = songs.Count(s => string.Equals(s.Album, keepAlbum, StringComparison.Ordinal)),
            requeued,
            jobId,
        });
    }

    internal static async Task<IResult> Dismiss(
        AlbumDismissRequest request, MusicHoarderDbContext db, ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Artist)
            || string.IsNullOrWhiteSpace(request.AlbumA)
            || string.IsNullOrWhiteSpace(request.AlbumB))
            return Results.BadRequest(new { message = "artist, albumA and albumB are required." });

        var artistKey = AlbumGroupKey.ComputeArtistKey(request.Artist);
        var keyA = TitleNormalizer.NormalizeForSearch(request.AlbumA);
        var keyB = TitleNormalizer.NormalizeForSearch(request.AlbumB);
        if (keyA.Length == 0 || keyB.Length == 0 || keyA == keyB)
            return Results.BadRequest(new { message = "The two album titles must normalize to distinct non-empty keys." });

        var (low, high) = string.CompareOrdinal(keyA, keyB) <= 0 ? (keyA, keyB) : (keyB, keyA);
        var ownerId = currentUser.UserId;

        var exists = await db.DedupDismissals.AnyAsync(
            d => d.Kind == DedupDismissalKind.AlbumPair
                && d.ScopeKey == artistKey && d.KeyLow == low && d.KeyHigh == high,
            ct);
        if (!exists)
        {
            db.DedupDismissals.Add(new DedupDismissal
            {
                OwnerUserId = ownerId,
                Kind = DedupDismissalKind.AlbumPair,
                ScopeKey = artistKey,
                KeyLow = low,
                KeyHigh = high,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(new { dismissed = true });
    }
}
