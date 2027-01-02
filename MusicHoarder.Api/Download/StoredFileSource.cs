using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Download;

/// <summary>
/// What the instance knows about where a stored file came from, for deciding whether another account may get
/// it. The library owner's downloads can come from videos only their own YouTube account opens, and nothing
/// recorded that, so such a file is not handed on before somebody looked.
/// </summary>
/// <param name="IsKnown">
/// False for a download no request accounts for any more: it may have come from any video, so it is not handed on.
/// </param>
/// <param name="Videos">
/// The YouTube videos it was fetched from by link. Each has to be open to everybody
/// (<see cref="YouTubeVisibility"/>) for the file to be handed on. A video that a search found is not among
/// them, as a search only finds public ones.
/// </param>
internal sealed record StoredFileSource(bool IsKnown, IReadOnlySet<string> Videos)
{
    /// <summary>Whether the file can be handed on without asking YouTube.</summary>
    public bool IsOpenToEverybody => IsKnown && Videos.Count == 0;

    /// <summary>Asset id → the source of each of <paramref name="files"/>.</summary>
    public static async Task<Dictionary<int, StoredFileSource>> FindAsync(
        MusicHoarderDbContext db, IReadOnlyCollection<StoredTrack> files, MusicEnricherOptions options, CancellationToken ct)
    {
        var ids = files.Select(f => f.AssetId).Distinct().ToList();
        // In any status: a request that is being retried still names the source of the file it fetched before.
        var requests = db.WishlistItems.IgnoreQueryFilters().AsNoTracking();
        var assets = db.AudioAssets.Where(a => ids.Contains(a.Id));
        var songs = db.Songs.IgnoreQueryFilters().Where(s => s.AudioAssetId != null && ids.Contains(s.AudioAssetId.Value));
        // A join per column: with them in one condition the database compares every request to every file.
        var fetched = (await assets
                .Join(requests, a => a.StoragePath, w => w.DownloadedFilePath, (a, w) => new { a.Id, Request = w })
                .ToListAsync(ct))
            .Concat(await songs
                .Join(requests, s => s.SourcePath, w => w.DownloadedFilePath, (s, w) => new { Id = s.AudioAssetId!.Value, Request = w })
                .ToListAsync(ct))
            .Concat(await songs
                .Join(requests, s => (int?)s.Id, w => w.DownloadedSongId, (s, w) => new { Id = s.AudioAssetId!.Value, Request = w })
                .ToListAsync(ct))
            .ToLookup(f => f.Id, f => f.Request);

        // An upgrade is searched for. The request of an upgraded song names the source of the file it had before.
        var upgrades = db.UpgradeRequests.IgnoreQueryFilters().Where(u => u.Status == UpgradeRequestStatus.Completed);
        var upgradedFiles = (await songs.Where(s => upgrades.Any(u => u.SongId == s.Id)).Select(s => s.AudioAssetId!.Value).ToListAsync(ct))
            .Concat(await assets
                .Join(db.Songs.IgnoreQueryFilters().Where(s => upgrades.Any(u => u.SongId == s.Id)), a => a.StoragePath, s => s.SourcePath, (a, s) => a.Id)
                .ToListAsync(ct))
            .ToHashSet();
        var requestedSongs = fetched.SelectMany(f => f).Select(w => w.DownloadedSongId).OfType<int>().Distinct().ToList();
        var upgradedSongs = (await upgrades.Where(u => requestedSongs.Contains(u.SongId)).Select(u => u.SongId).ToListAsync(ct)).ToHashSet();

        return files.DistinctBy(f => f.AssetId).ToDictionary(f => f.AssetId, file =>
        {
            var known = !IsDownload(file, options) || upgradedFiles.Contains(file.AssetId);
            var videos = new HashSet<string>(StringComparer.Ordinal);
            foreach (var request in fetched[file.AssetId])
            {
                if (request.DownloadedSongId is { } songId && upgradedSongs.Contains(songId))
                    continue;
                if (request.DownloadProvider is not (null or YtDlpDownloadProvider.ProviderName))
                    known = true;
                else if (request.Status == WishlistItemStatus.Downloaded && string.IsNullOrWhiteSpace(request.SourceUrl))
                    // Without a provider it is a file reused for a member, whose source another request has to tell.
                    known |= request.DownloadProvider is not null || LibraryOwner.Owns(request.OwnerUserId);
                else if (VideoIdOf(request) is { } video)
                {
                    known = true;
                    videos.Add(video);
                }
                else if (!string.IsNullOrWhiteSpace(request.SourceUrl))
                    return new StoredFileSource(false, videos);
            }
            return new StoredFileSource(known, videos);
        });
    }

    /// <summary>
    /// Whether the app fetched the file. One registered in the library folder is the copy of a download whose
    /// staged file was released. Uploads share the download folder, but somebody brought those.
    /// </summary>
    private static bool IsDownload(StoredTrack file, MusicEnricherOptions options) =>
        SongOriginResolver.IsUnder(file.StoragePath, options.DestinationDirectory)
        || (SongOriginResolver.IsUnder(file.StoragePath, options.DownloadDirectory)
            && !SongOriginResolver.IsUnder(file.StoragePath, options.ResolvedUploadDirectory));

    // The link of a request being retried may be a new one, which its stored file did not come from.
    private static string? VideoIdOf(WishlistItem request) =>
        request.DownloadedSourceId is { } source ? source
        : request.Status != WishlistItemStatus.Downloaded ? null
        : ImportUrlParser.TryParse(request.SourceUrl, out var kind, out var id) && kind == ImportUrlKind.YouTube ? id
        : request.YouTubeVideoId;
}
