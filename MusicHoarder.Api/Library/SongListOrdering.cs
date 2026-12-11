namespace MusicHoarder.Api.Library;

/// <summary>
/// Value-type key used by <see cref="SongListOrdering"/> so in-place <see cref="List{T}.Sort(Comparison{T})"/>
/// does not allocate per-comparison objects on the heap.
/// </summary>
internal readonly record struct SongSortKey(
    string? Artist,
    string? Album,
    int? TrackNumber,
    string? Title,
    string FileName,
    int Id,
    int? DiscNumber = null);

/// <summary>
/// Authoritative in-memory ordering for library song lists (<c>GET /songs</c>, <c>GET /api/albums</c>,
/// and <c>SharedSongProjection</c>).
///
/// <para>
/// Uses <see cref="StringComparer.InvariantCulture"/> to match <see cref="AlbumProjection"/> and
/// <see cref="int.CompareTo(int)"/> for numeric and identifier tie-breakers, keeping ordering
/// deterministic across unstable <see cref="List{T}.Sort(Comparison{T})"/> and unordered SQL reads.
/// </para>
/// </summary>
internal static class SongListOrdering
{
    private static readonly StringComparer Names = StringComparer.InvariantCulture;

    internal static int Compare(in SongSortKey a, in SongSortKey b, bool includeDisc = false)
    {
        var cmp = Names.Compare(a.Artist ?? string.Empty, b.Artist ?? string.Empty);
        if (cmp != 0) return cmp;

        cmp = Names.Compare(a.Album ?? string.Empty, b.Album ?? string.Empty);
        if (cmp != 0) return cmp;

        if (includeDisc)
        {
            cmp = (a.DiscNumber ?? 1).CompareTo(b.DiscNumber ?? 1);
            if (cmp != 0) return cmp;
        }

        cmp = (a.TrackNumber ?? 0).CompareTo(b.TrackNumber ?? 0);
        if (cmp != 0) return cmp;

        cmp = Names.Compare(a.Title ?? string.Empty, b.Title ?? string.Empty);
        if (cmp != 0) return cmp;

        cmp = Names.Compare(a.FileName, b.FileName);
        return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
    }

    internal static void SortInPlace<T>(List<T> rows, Func<T, SongSortKey> keySelector, bool includeDisc = false)
    {
        rows.Sort((a, b) => Compare(keySelector(a), keySelector(b), includeDisc));
    }
}
