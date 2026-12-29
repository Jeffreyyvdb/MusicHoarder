using System.Linq.Expressions;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Wishlist;

/// <summary>
/// The ids an import knows its track by, and the rule for which wishlist row is already that track.
/// </summary>
/// <param name="VouchedIsrc">
/// The ISRC the catalog gave for the Deezer id. One the client typed is not a key, so it never comes here.
/// </param>
internal sealed record ImportTrackKeys(
    string? SourceUrl,
    string? YouTubeVideoId,
    string? SpotifyTrackId,
    string? DeezerTrackId,
    string? VouchedIsrc)
{
    /// <summary>Every row that shares a key with the import, for <see cref="Match"/> to choose from.</summary>
    public Expression<Func<WishlistItem, bool>> SharesAKey()
    {
        // Locals, so EF sends each one as a parameter.
        var (sourceUrl, youTubeVideoId, spotifyTrackId, deezerTrackId, vouchedIsrc) = this;
        return w =>
            (sourceUrl != null && w.SourceUrl == sourceUrl) ||
            (youTubeVideoId != null && w.YouTubeVideoId == youTubeVideoId) ||
            (spotifyTrackId != null && w.SpotifyTrackId == spotifyTrackId) ||
            (deezerTrackId != null && w.DeezerTrackId == deezerTrackId) ||
            (vouchedIsrc != null && w.Isrc == vouchedIsrc);
    }

    /// <summary>
    /// The row this import is a repeat of. The Deezer id is unique per owner, so the row holding it wins:
    /// requeueing another match and giving it this id would collide with that row. An ISRC is only a
    /// fallback key.
    /// </summary>
    public ImportMatch Match(IReadOnlyList<WishlistItem> candidates)
    {
        var named = candidates.FirstOrDefault(HoldsDeezerId) ?? candidates.FirstOrDefault(Names);
        if (named is not null)
            return new ImportMatch(named, ByIsrcOnly: false);
        return candidates.Count > 0 ? new ImportMatch(candidates[0], ByIsrcOnly: true) : default;
    }

    private bool HoldsDeezerId(WishlistItem w) => DeezerTrackId != null && w.DeezerTrackId == DeezerTrackId;

    private bool Names(WishlistItem w) =>
        HoldsDeezerId(w) ||
        (SourceUrl != null && w.SourceUrl == SourceUrl) ||
        (YouTubeVideoId != null && w.YouTubeVideoId == YouTubeVideoId) ||
        (SpotifyTrackId != null && w.SpotifyTrackId == SpotifyTrackId);
}

/// <summary>The wishlist row an import is a repeat of, if there is one, and how it was recognised.</summary>
internal readonly record struct ImportMatch(WishlistItem? Item, bool ByIsrcOnly)
{
    /// <summary>
    /// A row found only through the ISRC is another import of the same recording (a Spotify like,
    /// a playlist). Requeueing it would restart a download in progress or fetch a finished one
    /// again, so it is only taken over when its download came to nothing or its song was removed.
    /// </summary>
    public bool LeavesTheRowAlone =>
        ByIsrcOnly
        && Item is { Status: not (WishlistItemStatus.Failed or WishlistItemStatus.NotFound) }
        && Item.DownloadedSong is not { IsDeleted: true }
        && !SongWasRemoved;

    /// <summary>
    /// It was delivered and is not in the library any more: its song was removed, or its file never became
    /// one. Removing a song leaves the row finished with no song linked once the worker has been by.
    /// </summary>
    public bool SongIsGone(DateTime now) => Item switch
    {
        { DownloadedSong: { } song } => song.IsDeleted,
        { Status: WishlistItemStatus.Downloaded, DownloadedSongId: null } => SongWasRemoved || now - Item.UpdatedAtUtc >= BecomesASong,
        _ => false,
    };

    /// <summary>How long a finished download may take to become a song before it counts as gone.</summary>
    private static readonly TimeSpan BecomesASong = TimeSpan.FromHours(1);

    /// <summary>
    /// The song is here or on its way in. Adding it again asks for a new download; liking it or putting
    /// it on a playlist must not. One that is gone has to be fetched again, or the like would wait for ever.
    /// </summary>
    public bool HasItsSong(DateTime now) => Item switch
    {
        null => false,
        { Status: WishlistItemStatus.Downloading } => true,
        { Status: WishlistItemStatus.Downloaded or WishlistItemStatus.SkippedOwned, DownloadedSong: not null } => !SongIsGone(now),
        { Status: WishlistItemStatus.Downloaded, DownloadedSongId: null } => !SongIsGone(now),
        _ => false,
    };

    /// <summary>The file this row downloaded was a song that has been removed.</summary>
    public bool SongWasRemoved { get; init; }
}

/// <summary>A track to import, with its metadata settled, and what it writes on the wishlist.</summary>
internal sealed record ImportedTrack(
    ImportTrackKeys Keys,
    string Title,
    string Artist,
    string? Album,
    string? Isrc,
    int DurationMs,
    string? CoverUrl,
    bool? DownloadMusicVideo)
{
    /// <summary>
    /// Queues a row for this track again under the import's title, artist and album. The ISRC, duration,
    /// cover and music-video choice replace the row's own only when the import has them.
    /// </summary>
    public void Requeue(WishlistItem existing, DateTime now)
    {
        existing.Requeue(now);
        existing.Title = Title;
        existing.Artist = Artist;
        existing.Album = Album;
        existing.Isrc = Isrc ?? existing.Isrc;
        existing.DeezerTrackId ??= Keys.DeezerTrackId;
        if (DurationMs > 0) existing.DurationMs = DurationMs;
        if (CoverUrl is not null) existing.AlbumArt = CoverUrl;
        if (DownloadMusicVideo is not null) existing.DownloadMusicVideo = DownloadMusicVideo;
        // A row imported before the column existed: it is this video, so give it the key.
        if (existing.SourceUrl == Keys.SourceUrl) existing.YouTubeVideoId ??= Keys.YouTubeVideoId;
        existing.UpdatedAtUtc = now;
    }

    public WishlistItem ToNewItem(Guid ownerId, DateTime now) => new()
    {
        OwnerUserId = ownerId,
        WishlistSourceId = null,
        SpotifyTrackId = Keys.SpotifyTrackId,
        DeezerTrackId = Keys.DeezerTrackId,
        SourceUrl = Keys.SourceUrl,
        YouTubeVideoId = Keys.YouTubeVideoId,
        Title = Title,
        Artist = Artist,
        Album = Album,
        Isrc = Isrc,
        DurationMs = DurationMs,
        AlbumArt = CoverUrl,
        DownloadMusicVideo = DownloadMusicVideo,
        // Manually imported "right now" — sort it to the top of the wishlist (which orders
        // by SpotifyAddedAtUtc desc) and prioritize it in the download batch.
        SpotifyAddedAtUtc = now,
        Status = WishlistItemStatus.Pending,
        CreatedAtUtc = now,
        UpdatedAtUtc = now,
    };
}
