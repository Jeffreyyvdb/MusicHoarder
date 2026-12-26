using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Download;

/// <summary>A stored file that is the recording a request asks for. Facts about the audio only, never whose it is.</summary>
internal sealed record StoredTrack(
    int AssetId,
    string Sha256,
    string StoragePath,
    string Container,
    long SizeBytes,
    int? Bitrate,
    int? DurationMs,
    int? DurationSeconds,
    string? Fingerprint);

/// <summary>
/// Finds the requests in a claimed batch whose recording is already stored on this instance for another
/// account (hosted storage only). It reads every library, so its answer stays inside the download
/// worker: nothing it returns names the other account, its song or its tags.
/// <para>
/// A wrong reuse is worse than a second download, so anything uncertain is no match. The own-library check
/// (<see cref="OwnedWishlistTracks"/>) accepts a normalized artist and title; this one never does. It wants:
/// </para>
/// <list type="bullet">
/// <item>One shared identifier: the Spotify id, the ISRC or the Deezer id, held by the song or by the
/// request that fetched its file. When both sides know an ISRC, they must agree.</item>
/// <item>The same lead artist, and the same <see cref="SpotifyTrackLibraryMatcher.VersionedTitle"/> for
/// every title the song has had, so a live take or a remix that was enriched as the studio song is no
/// match. No name of the song or its file may carry a version word the request does not, and an edit is
/// only the same edit when its whole title is.</item>
/// <item>A stored length within <see cref="DurationTolerance"/> of the requested one, with both known.</item>
/// <item>No doubt about the file: not a censored or possibly censored copy (<see cref="CleanEditCheck"/>),
/// not one anybody reported (<see cref="SongReport"/>), and not one enrichment sent to review.</item>
/// </list>
/// <para>
/// An album-shaped request wants that album's own recording, so there an ISRC counts only together with the
/// same album. A request pinned to a source URL wants that exact upload: only a file taken from the same
/// YouTube video matches, and only while no quality upgrade has replaced it.
/// </para>
/// </summary>
internal static partial class StoredTrackLookup
{
    /// <summary>Editions of one recording differ by less than this; a radio edit or an extended mix by more.</summary>
    internal static readonly TimeSpan DurationTolerance = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Item id → the stored files that satisfy it, best first: highest audio quality, then a file no
    /// library build has tagged. Items with no match are left out, and so are files
    /// <paramref name="requesterId"/> already has a live song on.
    /// </summary>
    public static async Task<Dictionary<int, List<StoredTrack>>> FindAsync(
        MusicHoarderDbContext db, Guid requesterId, IReadOnlyCollection<WishlistItem> items,
        MusicEnricherOptions options, CancellationToken ct)
    {
        var requests = items.Select(Request.From).OfType<Request>().ToList();
        if (requests.Count == 0)
            return [];

        var known = await LoadKnownAsync(db, requesterId, requests, options, ct);
        var found = new Dictionary<int, List<StoredTrack>>();
        foreach (var request in requests)
        {
            var matches = known
                .Where(k => request.VideoId is { } videoId ? k.VideoIds.Contains(videoId) : IsSameRecording(request, k))
                .OrderByDescending(k => AudioQuality.Score("." + k.File.Container, k.File.Bitrate))
                .ThenBy(k => k.IsTaggedCopy)
                .ThenBy(k => k.File.AssetId)
                .Select(k => k.File)
                .DistinctBy(f => f.AssetId)
                .ToList();
            if (matches.Count > 0)
                found[request.ItemId] = matches;
        }
        return found;
    }

    /// <summary>
    /// As <see cref="FindAsync"/>, for songs instead of requests: song id → the stored files that are its
    /// recording, its own among them when nothing speaks against it. Stricter, because here a working file would be
    /// replaced: every song found on a file has to agree, not only one of them.
    /// </summary>
    public static async Task<Dictionary<int, List<StoredTrack>>> FindForSongsAsync(
        MusicHoarderDbContext db, IEnumerable<SongMetadata> songs, MusicEnricherOptions options, CancellationToken ct)
    {
        var requests = songs
            .Select(s => Request.From(new WishlistItem
            {
                Id = s.Id,
                Title = s.Title ?? "",
                Artist = s.Artist ?? "",
                Album = s.Album,
                Isrc = s.Isrc,
                SpotifyTrackId = s.SpotifyId,
                DurationMs = s.DurationMs ?? 0,
                Origin = WishlistItemOrigin.UserRequested,
            }))
            .OfType<Request>()
            .ToList();
        if (requests.Count == 0)
            return [];

        var known = (await LoadKnownAsync(db, Guid.Empty, requests, options, ct)).ToLookup(k => k.File.AssetId);
        return requests.ToDictionary(
            r => r.ItemId,
            r => known.Where(file => file.All(k => IsSameRecording(r, k))).Select(file => file.First().File).ToList());
    }

    private static bool IsSameRecording(Request request, Known known)
    {
        if (known.IsDoubtful
            || request.Title.Length == 0
            || request.Artist.Length == 0
            || known.Artist != request.Artist
            || known.Titles.Any(t => t != request.Title)
            || known.PartNumbers.Any(p => p != request.PartNumbers)
            || known.Versions != request.Versions
            || !known.SpeedWords.SetEquals(request.SpeedWords)
            || ((request.Versions & ~VersionQualifier.StrongMask) != 0 && known.FullTitles.Any(t => t != request.FullTitle))
            || known.WasTaggedAsAnotherTrack(request)
            || known.WasMatchedToAnotherTrack(request)
            || known.UnrequestedCleanEdit(request))
            return false;

        if (request.DurationMs <= 0 || known.File.DurationMs is not { } stored
            || Math.Abs(stored - request.DurationMs) > DurationTolerance.TotalMilliseconds)
            return false;

        var sharesIsrc = request.Isrc.Length > 0 && known.Isrcs.Contains(request.Isrc);
        if (request.Isrc.Length > 0 && known.Isrcs.Count > 0 && !sharesIsrc)
            return false;

        return (request.SpotifyId is { } spotifyId && known.SpotifyIds.Contains(spotifyId))
            || (request.DeezerId is { } deezerId && known.DeezerIds.Contains(deezerId))
            || (sharesIsrc && (!request.IsAlbumShaped || (request.Album.Length > 0 && known.Albums.Contains(request.Album))));
    }

    private static async Task<List<Known>> LoadKnownAsync(
        MusicHoarderDbContext db, Guid requesterId, List<Request> requests, MusicEnricherOptions options, CancellationToken ct)
    {
        var spotifyIds = requests.Select(r => r.SpotifyId).OfType<string>().Distinct().ToList();
        var deezerIds = requests.Select(r => r.DeezerId).OfType<string>().Distinct().ToList();
        var videoIds = requests.Select(r => r.VideoId).OfType<string>().Distinct().ToList();
        var isrcs = requests.Select(r => r.Isrc).Where(i => i.Length > 0).Distinct().ToList();

        // A file fetched for one of these tracks proves what it is even before its song has been enriched.
        var fetched = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ExcludingDemoTenant()
            .Where(w => w.OwnerUserId != requesterId
                && w.Status == WishlistItemStatus.Downloaded
                && w.DownloadedFilePath != null
                && ((w.SourceUrl == null
                        && ((w.SpotifyTrackId != null && spotifyIds.Contains(w.SpotifyTrackId))
                            || (w.DeezerTrackId != null && deezerIds.Contains(w.DeezerTrackId))
                            || (w.Isrc != null && isrcs.Contains(w.Isrc.Trim().ToUpper().Replace("-", "")))))
                    // A song reused from a stored file has no provider, and its video id only when it was pinned to it.
                    || ((w.DownloadProvider == YtDlpDownloadProvider.ProviderName || w.DownloadProvider == null)
                        && w.DownloadedSourceId != null && videoIds.Contains(w.DownloadedSourceId))))
            .Select(w => new Fetched(
                w.DownloadedSongId, w.DownloadedFilePath!, w.SourceUrl != null, w.SpotifyTrackId, w.DeezerTrackId,
                w.Isrc, w.Title, w.Artist, w.Album,
                w.DownloadProvider == YtDlpDownloadProvider.ProviderName || w.DownloadProvider == null ? w.DownloadedSourceId : null))
            .ToListAsync(ct);
        var fetchedSongIds = fetched.Select(f => f.SongId).OfType<int>().Distinct().ToList();
        var fetchedPaths = fetched.Select(f => f.Path).Distinct().ToList();

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ExcludingDemoTenant()
            .Where(s => s.OwnerUserId != requesterId && s.DeletedAtUtc == null && !s.IsSynthetic)
            .Where(s => (s.SpotifyId != null && spotifyIds.Contains(s.SpotifyId))
                || (s.Isrc != null && isrcs.Contains(s.Isrc.Trim().ToUpper().Replace("-", "")))
                || fetchedSongIds.Contains(s.Id)
                || fetchedPaths.Contains(s.SourcePath))
            .Select(s => new Song(
                s.Id, s.OwnerUserId, s.AudioAssetId, s.SourcePath, s.FileName, s.SourceReleasedAtUtc != null,
                s.Title, s.OriginalMetadataCaptured ? s.OriginalTitle : null,
                s.Artist, s.OriginalMetadataCaptured ? s.OriginalArtist : null, s.Album, s.OriginalAlbum,
                s.SpotifyId, s.OriginalMetadataCaptured ? s.OriginalSpotifyId : null,
                s.Isrc, s.OriginalMetadataCaptured ? s.OriginalIsrc : null, s.IsManuallyApproved, s.MatchWarnings, s.EnrichmentStatus, s.DuplicateOfId,
                s.DurationMs, s.DurationSeconds, s.Fingerprint))
            .ToListAsync(ct);

        var assetIds = songs.Select(s => s.AssetId).OfType<int>().Distinct().ToList();
        var paths = fetchedPaths
            .Concat(songs.Where(s => s.AssetId is null && !s.IsReleased).Select(s => s.SourcePath))
            .Distinct()
            .ToList();
        var assets = await db.AudioAssets
            .AsNoTracking()
            .Where(a => a.PurgedAtUtc == null && (assetIds.Contains(a.Id) || paths.Contains(a.StoragePath)))
            .ToListAsync(ct);
        if (assets.Count == 0)
            return [];
        var assetsById = assets.ToDictionary(a => a.Id);
        var assetsByPath = assets.GroupBy(a => a.StoragePath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var foundIds = assets.Select(a => a.Id).ToList();
        var foundPaths = assets.Select(a => a.StoragePath).ToList();
        // Each row, in any library and removed or not, that plays or played one of these files.
        var players = db.Songs.IgnoreQueryFilters()
            .Where(s => (s.AudioAssetId != null && foundIds.Contains(s.AudioAssetId.Value)) || foundPaths.Contains(s.SourcePath));
        var held = (await players
                .Where(s => s.OwnerUserId == requesterId && s.DeletedAtUtc == null)
                .Select(s => new { s.AudioAssetId, s.SourcePath })
                .ToListAsync(ct))
            .Select(s => s.AudioAssetId ?? assetsByPath.GetValueOrDefault(s.SourcePath)?.Id)
            .ToHashSet();
        var reported = (await players
                .Where(s => db.SongReports.IgnoreQueryFilters().Any(r => r.SongId == s.Id))
                .Select(s => new { s.AudioAssetId, s.SourcePath })
                .ToListAsync(ct))
            .Select(s => s.AudioAssetId ?? assetsByPath.GetValueOrDefault(s.SourcePath)?.Id)
            .ToHashSet();
        var suspectSongs = songs.Select(s => s.Id).Concat(songs.Select(s => s.KeeperId).OfType<int>()).Distinct().ToList();
        var censored = (await db.CleanEditChecks
                .IgnoreQueryFilters()
                .Where(c => (c.Verdict == CleanEditVerdict.CleanMaster
                        || c.Verdict == CleanEditVerdict.MutedWords
                        || c.Verdict == CleanEditVerdict.Inconclusive)
                    && (suspectSongs.Contains(c.SongId) || players.Any(p => p.Id == c.SongId)))
                .Join(db.Songs.IgnoreQueryFilters(), c => c.SongId, s => s.Id, (c, s) => new { c.SongId, s.AudioAssetId, s.SourcePath })
                .ToListAsync(ct));
        var censoredSongs = censored.Select(c => c.SongId).ToHashSet();
        var censoredAssets = censored
            .Select(c => c.AudioAssetId ?? assetsByPath.GetValueOrDefault(c.SourcePath)?.Id)
            .OfType<int>()
            .ToHashSet();
        var songIds = songs.Select(s => s.Id).ToList();
        var upgraded = videoIds.Count == 0
            ? []
            : (await db.UpgradeRequests
                .IgnoreQueryFilters()
                .Where(u => songIds.Contains(u.SongId) && u.Status == UpgradeRequestStatus.Completed)
                .Select(u => u.SongId)
                .ToListAsync(ct)).ToHashSet();

        bool Usable(AudioAsset asset) => !held.Contains(asset.Id) && !reported.Contains(asset.Id);
        bool IsTagged(AudioAsset asset) => SongOriginResolver.IsUnder(asset.StoragePath, options.DestinationDirectory);

        var known = new List<Known>();
        foreach (var song in songs)
        {
            var asset = song.AssetId is { } id
                ? assetsById.GetValueOrDefault(id)
                : song.IsReleased ? null : assetsByPath.GetValueOrDefault(song.SourcePath);
            if (asset is null || !Usable(asset))
                continue;
            var requestsForIt = fetched
                .Where(f => f.SongId == song.Id || (f.SongId is null && f.Path == song.SourcePath))
                .ToList();
            var byTrack = requestsForIt.Where(f => !f.IsPinned).ToList();
            var doubtful = song.Status is EnrichmentStatus.NeedsReview or EnrichmentStatus.Failed
                // A member's own review names the song for them. It is no evidence for anybody else.
                || (song.IsApproved && !LibraryOwner.Owns(song.OwnerId))
                || censoredSongs.Contains(song.Id)
                || (song.KeeperId is { } keeper && censoredSongs.Contains(keeper))
                || censoredAssets.Contains(asset.Id)
                // Enrichment gave it another artist than the file named, as it does for a cover.
                || (LeadArtist(song.OriginalArtist) is { Length: > 0 } arrivedAs && arrivedAs != LeadArtist(song.Artist))
                // The row was read from this very file, so another length means it is linked to the wrong one.
                || (song.DurationMs is { } own && asset.DurationMs is { } stored
                    && Math.Abs(own - stored) > DurationTolerance.TotalMilliseconds);
            known.Add(new Known(
                new StoredTrack(
                    asset.Id, asset.Sha256, asset.StoragePath, asset.Container, asset.SizeBytes, asset.Bitrate, asset.DurationMs,
                    song.DurationSeconds, asset.Fingerprint ?? song.Fingerprint),
                IsTagged(asset),
                doubtful,
                song.Artist,
                [song.Title, .. song.OriginalTitle is { } original ? [original] : Array.Empty<string?>()],
                [song.Album, song.OriginalAlbum, Path.GetFileNameWithoutExtension(song.FileName)],
                [song.Album, song.OriginalAlbum, .. byTrack.Select(f => f.Album)],
                [song.SpotifyId, .. byTrack.Select(f => f.SpotifyId)],
                [.. byTrack.Select(f => f.DeezerId)],
                [song.Isrc, .. byTrack.Select(f => f.Isrc)],
                upgraded.Contains(song.Id) ? [] : [.. requestsForIt.Select(f => f.SourceVideoId)],
                song.SpotifyId,
                song.Isrc,
                song.OriginalSpotifyId,
                song.OriginalIsrc,
                song.IsApproved || song.MatchWarnings?.Contains("isrc_mismatch", StringComparison.Ordinal) == true));
        }

        // The library owner's downloads become songs only at the next scan; until then the request is all there is.
        foreach (var group in fetched.Where(f => f.SongId is null && !songs.Any(s => s.SourcePath == f.Path)).GroupBy(f => f.Path))
        {
            if (assetsByPath.GetValueOrDefault(group.Key) is not { } asset || !Usable(asset))
                continue;
            foreach (var request in group)
            {
                known.Add(new Known(
                    new StoredTrack(
                        asset.Id, asset.Sha256, asset.StoragePath, asset.Container, asset.SizeBytes, asset.Bitrate, asset.DurationMs,
                        DurationSeconds: null, asset.Fingerprint),
                    IsTagged(asset),
                    censoredAssets.Contains(asset.Id),
                    request.Artist,
                    [request.Title],
                    [request.Album],
                    request.IsPinned ? [] : [request.Album],
                    request.IsPinned ? [] : [request.SpotifyId],
                    request.IsPinned ? [] : [request.DeezerId],
                    request.IsPinned ? [] : [request.Isrc],
                    [request.SourceVideoId]));
            }
        }
        return known;
    }

    private static string LeadArtist(string? artist) =>
        TitleNormalizer.NormalizeArtistKey(ArtistCreditNormalizer.GetPrimaryArtist(artist));

    private static string AlbumKey(string? album) => TitleNormalizer.NormalizeArtistKey(album);

    // The qualifiers that can mean other audio. An edit is one here: it is often censored, and within seconds of the original.
    internal static VersionQualifiers AudioVersions(string? name) => VersionQualifier.Detect(name)
        & (VersionQualifier.StrongMask | VersionQualifiers.Edit | VersionQualifiers.Radio | VersionQualifiers.Extended);

    private static IEnumerable<string> SpeedWordsIn(string? name) =>
        name is null ? [] : SpeedWordPattern().Matches(name.Replace('_', ' ')).Select(m => m.Value.ToLowerInvariant()[..4]);

    [GeneratedRegex(@"\b(?:sped|speed)[\s-]*up\b|\bslowed\b|\breverb\b|\bnightcore\b|\bdaycore\b|\bchopped\b|\b8d\s+audio\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpeedWordPattern();

    private static HashSet<string> Set(IEnumerable<string?> values) =>
        values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToHashSet(StringComparer.Ordinal);

    private sealed record Fetched(
        int? SongId, string Path, bool IsPinned, string? SpotifyId, string? DeezerId, string? Isrc,
        string Title, string Artist, string? Album, string? SourceVideoId);

    private sealed record Song(
        int Id, Guid OwnerId, int? AssetId, string SourcePath, string FileName, bool IsReleased,
        string? Title, string? OriginalTitle, string? Artist, string? OriginalArtist, string? Album, string? OriginalAlbum,
        string? SpotifyId, string? OriginalSpotifyId, string? Isrc, string? OriginalIsrc, bool IsApproved, string? MatchWarnings, EnrichmentStatus Status, int? KeeperId,
        int? DurationMs, int? DurationSeconds, string? Fingerprint);

    /// <summary>What an item asks for, normalized. <see cref="VideoId"/> is set for a pinned request, and is then all that counts.</summary>
    private sealed record Request(
        int ItemId, string? VideoId, bool IsAlbumShaped, string? SpotifyId, string? DeezerId, string Isrc,
        string Artist, string Title, string PartNumbers, string Album, VersionQualifiers Versions, int DurationMs,
        string RawArtist, string RawTitle)
    {
        public string FullTitle { get; } = TitleNormalizer.NormalizeArtistKey(RawTitle);
        public IReadOnlySet<string> SpeedWords { get; init; } = Set([]);

        /// <summary>Null for an item no stored file can answer: pinned to a URL that names no YouTube video.</summary>
        public static Request? From(WishlistItem item)
        {
            // A source picked by hand is wanted as picked; the item's video id may still name an earlier one.
            if (item.PreferredDownloadProvider is not null
                || (item.SourceUrl is not null && string.IsNullOrWhiteSpace(item.YouTubeVideoId)))
                return null;
            return new Request(
                item.Id,
                item.SourceUrl is null ? null : item.YouTubeVideoId,
                item.Origin != WishlistItemOrigin.UserRequested,
                item.SpotifyTrackId.NullIfBlank(),
                item.DeezerTrackId.NullIfBlank(),
                ProviderIdentity.NormalizeIsrc(item.Isrc),
                LeadArtist(item.Artist),
                SpotifyTrackLibraryMatcher.VersionedTitle(item.Title),
                SpotifyTrackLibraryMatcher.PartNumbers(item.Title),
                AlbumKey(item.Album),
                AudioVersions(item.Title) | AudioVersions(item.Album),
                item.DurationMs,
                item.Artist,
                item.Title)
            {
                SpeedWords = Set(SpeedWordsIn(item.Title).Concat(SpeedWordsIn(item.Album))),
            };
        }
    }

    /// <summary>A stored file and everything the libraries that hold it know about it, normalized like a <see cref="Request"/>.</summary>
    private sealed class Known(
        StoredTrack file, bool isTaggedCopy, bool isDoubtful, string? artist, string?[] titles, string?[] otherNames,
        string?[] albums, string?[] spotifyIds, string?[] deezerIds, string?[] isrcs, string?[] videoIds,
        string? songSpotifyId = null, string? songIsrc = null, string? originalSpotifyId = null, string? originalIsrc = null, bool matchedAgainstIsrc = false)
    {
        public StoredTrack File { get; } = file;
        public bool IsTaggedCopy { get; } = isTaggedCopy;
        public bool IsDoubtful { get; } = isDoubtful;
        public string Artist { get; } = LeadArtist(artist);
        public IReadOnlyList<string> Titles { get; } = [.. titles.Select(SpotifyTrackLibraryMatcher.VersionedTitle)];
        public IReadOnlyList<string> PartNumbers { get; } = [.. titles.Select(SpotifyTrackLibraryMatcher.PartNumbers)];
        public VersionQualifiers Versions { get; } =
            titles.Concat(otherNames).Concat(albums).Aggregate(VersionQualifiers.None, (all, name) => all | AudioVersions(name));
        public IReadOnlyList<string> FullTitles { get; } = [.. titles.Select(TitleNormalizer.NormalizeArtistKey)];
        public IReadOnlySet<string> SpeedWords { get; } = Set(titles.Concat(otherNames).Concat(albums).SelectMany(SpeedWordsIn));
        public IReadOnlySet<string> Albums { get; } = Set(albums.Select(AlbumKey));
        public IReadOnlySet<string> SpotifyIds { get; } = Set(spotifyIds);
        public IReadOnlySet<string> DeezerIds { get; } = Set(deezerIds);
        public IReadOnlySet<string> Isrcs { get; } = Set(isrcs.Select(ProviderIdentity.NormalizeIsrc));
        public IReadOnlySet<string> VideoIds { get; } = Set(videoIds);

        /// <summary>
        /// The ids the file arrived with name another track. Enrichment replaces a song's ids with those of its
        /// match, so a clean edit matched to the explicit recording still shows what it is here. A match made by hand
        /// can go against the file's own ISRC.
        /// </summary>
        public bool WasTaggedAsAnotherTrack(Request request)
        {
            var isrc = ProviderIdentity.NormalizeIsrc(originalIsrc);
            if (isrc.Length > 0 && request.Isrc.Length > 0)
                return isrc != request.Isrc;
            if (!string.IsNullOrWhiteSpace(originalSpotifyId) && request.SpotifyId is { } spotifyId)
                return originalSpotifyId != spotifyId;
            // Without an ISRC in the request, the shared id is only as good as the match that gave it to the song.
            return isrc.Length > 0 && (matchedAgainstIsrc || Isrcs.Any(i => i != isrc));
        }

        /// <summary>
        /// Enrichment recognised the song as another track than the one its file was fetched for, so the
        /// ids of that request say nothing about the audio.
        /// </summary>
        public bool WasMatchedToAnotherTrack(Request request)
        {
            var isrc = ProviderIdentity.NormalizeIsrc(songIsrc);
            if (isrc.Length > 0 && request.Isrc.Length > 0)
                return isrc != request.Isrc;
            // Where the request lacks an id, only the request that fetched the file can show that it was another track.
            if (!string.IsNullOrWhiteSpace(songSpotifyId)
                && (request.SpotifyId is { } spotifyId ? songSpotifyId != spotifyId : SpotifyIds.Any(id => id != songSpotifyId)))
                return true;
            return isrc.Length > 0 && Isrcs.Any(i => i != isrc);
        }

        public bool UnrequestedCleanEdit(Request request) =>
            titles.Concat(otherNames).Any(name =>
                name is not null && CleanEditLabel.IsUnrequestedCleanEdit(name, request.RawArtist, request.RawTitle));
    }
}
