namespace MusicHoarder.Api.Persistence;

/// <summary>
/// A playlist a requested song goes on once it is in the library. The row lasts until
/// <see cref="Library.ArrivalWishes"/> has put the song there.
/// </summary>
public class WishlistItemPlaylist
{
    public int WishlistItemId { get; set; }
    public WishlistItem WishlistItem { get; set; } = null!;

    public int PlaylistId { get; set; }
    public Playlist Playlist { get; set; } = null!;

    /// <summary>When the person added it, which is also the order several songs arrive on the playlist in.</summary>
    public DateTime AddedAtUtc { get; set; }
}
