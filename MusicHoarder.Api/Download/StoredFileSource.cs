using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Common;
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
        if (ids.Count == 0)
            return [];
        // A request that is being retried still names the source of the file it fetched before. One that was
        // answered with a song already in the library never fetched that song's file.
        var requests = db.WishlistItems.IgnoreQueryFilters().AsNoTracking().Where(w => w.Status != WishlistItemStatus.SkippedOwned);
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

        // An upgrade is searched for, and the request of an upgraded song names the source of the file it had before.
        // By path, as the song can have moved on to yet another file since.
        var upgrades = db.UpgradeRequests.IgnoreQueryFilters()
            .Where(u => u.Status == UpgradeRequestStatus.Completed && u.DownloadedFilePath != null);
        var upgraded = (await assets
                .Join(upgrades, a => a.StoragePath, u => u.DownloadedFilePath, (a, u) => new { a.Id, Path = u.DownloadedFilePath, u.CandidateInfoJson })
                .ToListAsync(ct))
            .Concat(await songs
                .Join(upgrades, s => s.SourcePath, u => u.DownloadedFilePath, (s, u) => new { Id = s.AudioAssetId!.Value, Path = u.DownloadedFilePath, u.CandidateInfoJson })
                .ToListAsync(ct))
            .ToLookup(u => u.Id);

        return files.DistinctBy(f => f.AssetId).ToDictionary(f => f.AssetId, file =>
        {
            var known = !IsDownload(file, options) || upgraded[file.AssetId].Any(u => !IsFromYouTube(u.CandidateInfoJson));
            var videos = new HashSet<string>(StringComparer.Ordinal);
            foreach (var request in fetched[file.AssetId].Where(r => r.DownloadedFilePath is null || upgraded[file.AssetId].All(u => u.Path != r.DownloadedFilePath)))
            {
                // A failed retry leaves the file it fetched before, under the name of the provider that failed.
                var provider = request.Status == WishlistItemStatus.Downloaded ? request.DownloadProvider : null;
                if (provider is not null
                    && (provider != YtDlpDownloadProvider.ProviderName || string.IsNullOrWhiteSpace(request.SourceUrl)))
                    known = true;
                // Without a provider or a link it is a file another account's request fetched, which has to tell.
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

    // An upgrade does not record which video it took, so nobody can ask whether that one is open.
    private static bool IsFromYouTube(string? upgradeCandidate)
    {
        if (string.IsNullOrWhiteSpace(upgradeCandidate))
            return false;
        using var candidate = JsonDocument.Parse(upgradeCandidate);
        return candidate.RootElement.StringOrNull("provider") == YtDlpDownloadProvider.ProviderName;
    }

    /// <summary>
    /// Whether the app fetched the file. One registered in the library folder is the copy of a download whose
    /// staged file was released. Uploads share the download folder, but somebody brought those.
    /// </summary>
    private static bool IsDownload(StoredTrack file, MusicEnricherOptions options)
    {
        bool IsIn(string folder) => SongOriginResolver.IsUnder(file.StoragePath, AudioAssetRegistry.NormalizePath(folder));
        return IsIn(options.DestinationDirectory)
            || (IsIn(options.DownloadDirectory) && !IsIn(options.ResolvedUploadDirectory));
    }

    // The link alone only tells for a finished download: a request being retried may have a new one, and one
    // without a provider may have moved on to another file.
    private static string? VideoIdOf(WishlistItem request)
    {
        if (request.DownloadedSourceId is { } source)
            return source;
        if (request is not { Status: WishlistItemStatus.Downloaded, DownloadProvider: YtDlpDownloadProvider.ProviderName })
            return null;
        return ImportUrlParser.TryParse(request.SourceUrl, out var kind, out var id) && kind == ImportUrlKind.YouTube ? id : null;
    }
}
