using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Where the files an account reported as wrong for one track came from, so asking for that track again
/// does not fetch the same file (<see cref="SongReport"/>).
/// </summary>
/// <param name="SourceIds">Media ids a search must not pick, such as YouTube video ids.</param>
/// <param name="Providers">
/// Providers that name no source id for what they deliver. They would answer with the same file, so they
/// are not asked again for this track.
/// </param>
/// <param name="Files">SHA-256 of the reported files, for a source that delivers the same bytes under another id.</param>
internal sealed record ReportedSources(
    IReadOnlySet<string> SourceIds, IReadOnlySet<string> Providers, IReadOnlySet<string> Files)
{
    /// <summary>
    /// Item id → what was reported for its track. An item pinned to a URL is left out: that upload was asked
    /// for by name. With <paramref name="replacementsOnly"/> only a report that asked for another copy counts:
    /// in folder mode retrying a track after a plain report fetches it as it always did.
    /// </summary>
    public static async Task<Dictionary<int, ReportedSources>> FindAsync(
        MusicHoarderDbContext db, Guid ownerId, IReadOnlyCollection<WishlistItem> items, bool replacementsOnly,
        CancellationToken ct)
    {
        var searched = items.Where(i => string.IsNullOrWhiteSpace(i.SourceUrl)).ToList();
        if (searched.Count == 0)
            return [];

        var reports = await db.SongReports
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.OwnerUserId == ownerId && (!replacementsOnly || r.ReplacementRequested))
            .Select(r => new
            {
                r.SongId, r.WishlistItemId, r.SpotifyTrackId, r.DeezerTrackId, r.Isrc, r.DownloadProvider, r.DownloadedSourceId,
            })
            .ToListAsync(ct);
        if (reports.Count == 0)
            return [];

        var songIds = reports.Select(r => r.SongId).OfType<int>().Distinct().ToList();
        var files = (await db.Songs
                .IgnoreQueryFilters()
                .Where(s => songIds.Contains(s.Id))
                .SelectMany(
                    s => db.AudioAssets.Where(a => a.Id == s.AudioAssetId || a.StoragePath == s.SourcePath),
                    (s, a) => new { s.Id, a.Sha256 })
                .ToListAsync(ct))
            .ToLookup(f => f.Id, f => f.Sha256);

        var found = new Dictionary<int, ReportedSources>();
        foreach (var item in searched)
        {
            var isrc = ProviderIdentity.NormalizeIsrc(item.Isrc);
            var own = reports
                .Where(r => r.WishlistItemId == item.Id
                    || (r.SpotifyTrackId is not null && r.SpotifyTrackId == item.SpotifyTrackId)
                    || (r.DeezerTrackId is not null && r.DeezerTrackId == item.DeezerTrackId)
                    || (isrc.Length > 0 && ProviderIdentity.NormalizeIsrc(r.Isrc) == isrc))
                .ToList();
            if (own.Count == 0)
                continue;
            found[item.Id] = new ReportedSources(
                own.Select(r => r.DownloadedSourceId).OfType<string>().ToHashSet(StringComparer.Ordinal),
                own.Where(r => r.DownloadedSourceId is null).Select(r => r.DownloadProvider).OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                own.Where(r => r.SongId is not null).SelectMany(r => files[r.SongId!.Value])
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
        return found;
    }
}
