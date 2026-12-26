using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MusicHoarder.Api.Subsonic;

/// <summary>
/// Stable, deterministic, collision-free IDs for songs, albums, artists, playlists, and cover art
/// across the OpenSubsonic facade so third-party client caches remain valid across restarts.
/// </summary>
public static class SubsonicIds
{
    public const string SongPrefix = "s-";
    public const string AlbumPrefix = "al-";
    public const string ArtistPrefix = "ar-";
    public const string PlaylistPrefix = "pl-";

    public static string ForSong(int songId) =>
        string.Create(CultureInfo.InvariantCulture, $"{SongPrefix}{songId}");

    public static string ForPlaylist(int playlistId) =>
        string.Create(CultureInfo.InvariantCulture, $"{PlaylistPrefix}{playlistId}");

    public static string ForArtist(string artistName)
    {
        var normalized = NormalizeKey(artistName);
        return ArtistPrefix + HashHex16(normalized);
    }

    public static string ForAlbum(string artistName, string albumName)
    {
        var normalized = $"{NormalizeKey(artistName)}\0{NormalizeKey(albumName)}";
        return AlbumPrefix + HashHex16(normalized);
    }

    public static bool TryParseSongId(string? raw, out int songId)
    {
        songId = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith(SongPrefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[SongPrefix.Length..];

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out songId) && songId > 0;
    }

    public static bool TryParsePlaylistId(string? raw, out int playlistId)
    {
        playlistId = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith(PlaylistPrefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[PlaylistPrefix.Length..];

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out playlistId) && playlistId > 0;
    }

    public static bool IsAlbumId(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.Trim().StartsWith(AlbumPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsArtistId(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.Trim().StartsWith(ArtistPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsPlaylistId(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.Trim().StartsWith(PlaylistPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsSongId(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.Trim().StartsWith(SongPrefix, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeKey(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant();

    private static string HashHex16(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes.AsSpan(0, 8)).ToLowerInvariant();
    }
}
