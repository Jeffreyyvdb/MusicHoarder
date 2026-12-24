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
internal sealed record ReportedSources(IReadOnlySet<string> SourceIds, IReadOnlySet<string> Providers)
{
    /// <summary>
    /// Item id → what was reported for its track. An item pinned to a URL is left out: that upload was asked
    /// for by name.
    /// </summary>
    public static async Task<Dictionary<int, ReportedSources>> FindAsync(
        MusicHoarderDbContext db, Guid ownerId, IReadOnlyCollection<WishlistItem> items, CancellationToken ct)
    {
        var searched = items.Where(i => string.IsNullOrWhiteSpace(i.SourceUrl)).ToList();
        if (searched.Count == 0)
            return [];

        var reports = await db.SongReports
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.OwnerUserId == ownerId && r.DownloadProvider != null)
            .Select(r => new { r.WishlistItemId, r.SpotifyTrackId, r.DeezerTrackId, r.Isrc, r.DownloadProvider, r.DownloadedSourceId })
            .ToListAsync(ct);
        if (reports.Count == 0)
            return [];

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
                own.Where(r => r.DownloadedSourceId is null).Select(r => r.DownloadProvider!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
        return found;
    }
}
