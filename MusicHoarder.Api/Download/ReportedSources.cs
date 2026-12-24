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
/// <param name="Fingerprints">Their audio fingerprints, for a stored file with the same audio and other tags or artwork.</param>
internal sealed record ReportedSources(
    IReadOnlySet<string> SourceIds, IReadOnlySet<string> Providers, IReadOnlySet<string> Files,
    IReadOnlySet<string> Fingerprints)
{
    /// <summary>
    /// Whether a stored file is what was reported: the same bytes or audio, or fetched from the same source.
    /// Two downloads of one source differ in the tags and artwork written into them, so in their hash too.
    /// </summary>
    public bool Cover(StoredTrack track, IEnumerable<StoredOrigin> origins) =>
        Files.Contains(track.Sha256)
        || (track.Fingerprint is { Length: > 0 } fingerprint && Fingerprints.Contains(fingerprint))
        || origins.Any(o => o.SourceId is { } id ? SourceIds.Contains(id) : Providers.Contains(o.Provider));

    /// <summary>
    /// Asset id → where any account's download fetched that file. A request whose song has been upgraded
    /// since says nothing about the file the song plays now.
    /// </summary>
    public static async Task<ILookup<int, StoredOrigin>> OriginsAsync(
        MusicHoarderDbContext db, IReadOnlyCollection<int> assetIds, CancellationToken ct)
    {
        var downloads = db.WishlistItems.IgnoreQueryFilters().Where(w =>
            w.DownloadProvider != null
            && w.Status == WishlistItemStatus.Downloaded
            && !db.UpgradeRequests.IgnoreQueryFilters().Any(u =>
                u.SongId == w.DownloadedSongId && u.Status == UpgradeRequestStatus.Completed));
        // Two joins on one column each: with both in one condition the database compares every request to every file.
        var byPath = await db.AudioAssets
            .Where(a => assetIds.Contains(a.Id))
            .Join(downloads, a => a.StoragePath, w => w.DownloadedFilePath,
                (a, w) => new { a.Id, w.DownloadProvider, w.DownloadedSourceId })
            .ToListAsync(ct);
        var bySong = await db.Songs.IgnoreQueryFilters()
            .Where(s => s.AudioAssetId != null && assetIds.Contains(s.AudioAssetId.Value))
            .Join(downloads, s => (int?)s.Id, w => w.DownloadedSongId,
                (s, w) => new { Id = s.AudioAssetId!.Value, w.DownloadProvider, w.DownloadedSourceId })
            .ToListAsync(ct);
        return byPath.Concat(bySong).ToLookup(o => o.Id, o => new StoredOrigin(o.DownloadProvider!, o.DownloadedSourceId));
    }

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
                    (s, a) => new { s.Id, a.Sha256, SongFingerprint = s.Fingerprint, a.Fingerprint })
                .ToListAsync(ct))
            .ToLookup(f => f.Id);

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
                own.Where(r => r.SongId is not null).SelectMany(r => files[r.SongId!.Value]).Select(f => f.Sha256)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                own.Where(r => r.SongId is not null).SelectMany(r => files[r.SongId!.Value])
                    .SelectMany(f => new[] { f.SongFingerprint, f.Fingerprint })
                    .Where(f => !string.IsNullOrEmpty(f)).Select(f => f!)
                    .ToHashSet(StringComparer.Ordinal));
        }
        return found;
    }
}

/// <summary>What fetched a stored file. <paramref name="SourceId"/> is null for a provider that names none.</summary>
internal readonly record struct StoredOrigin(string Provider, string? SourceId);
