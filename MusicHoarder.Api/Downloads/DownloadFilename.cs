using System.Text;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Downloads;

/// <summary>
/// Sanitizes filenames and ZIP entry names for browser downloads without ever exposing server host paths.
/// </summary>
internal static class DownloadFilename
{
    private const int MaxStemLength = 120;

    /// <summary>
    /// Uniform 403 payload returned by every browser download endpoint when
    /// <c>MusicEnricher:EnableDownloads</c> is disabled.
    /// </summary>
    internal static IResult DownloadsDisabled() =>
        Results.Json(
            new
            {
                error = "downloads_disabled",
                message = "Browser downloads are disabled on this server.",
            },
            statusCode: StatusCodes.Status403Forbidden);

    internal static string SanitizeStem(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        // Strip control characters and path separators before delegating to DestinationPathResolver.Sanitize.
        var cleaned = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                continue;
            cleaned.Append(ch is '/' or '\\' ? ' ' : ch);
        }

        var stem = DestinationPathResolver.Sanitize(cleaned.ToString()).Trim().Trim('.');
        if (stem.Length > MaxStemLength)
            stem = stem[..MaxStemLength].Trim().Trim('.');

        return stem.Length == 0 ? fallback : stem;
    }

    internal static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return string.Empty;

        var trimmed = extension.Trim();
        if (!trimmed.StartsWith('.'))
            trimmed = "." + trimmed;

        var sb = new StringBuilder(trimmed.Length);
        sb.Append('.');
        for (var i = 1; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (char.IsAsciiLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.Length > 1 ? sb.ToString() : string.Empty;
    }

    /// <summary>
    /// Builds a clean attachment filename for a single song using tags (or the basename of
    /// <paramref name="fileName"/> when tags are missing). Never reads host directory paths.
    /// </summary>
    internal static string ForSong(
        int? trackNumber,
        string? artist,
        string? title,
        string? fileName,
        string? extension)
    {
        var ext = NormalizeExtension(extension);
        var cleanTitle = title?.Trim();
        var cleanArtist = artist?.Trim();

        string rawStem;
        if (!string.IsNullOrEmpty(cleanTitle))
        {
            var prefix = trackNumber is > 0 ? $"{trackNumber.Value:D2} - " : string.Empty;
            rawStem = !string.IsNullOrEmpty(cleanArtist)
                ? $"{prefix}{cleanArtist} - {cleanTitle}"
                : $"{prefix}{cleanTitle}";
        }
        else if (!string.IsNullOrWhiteSpace(fileName))
        {
            rawStem = Path.GetFileNameWithoutExtension(fileName);
        }
        else
        {
            rawStem = "track";
        }

        return SanitizeStem(rawStem, "track") + ext;
    }

    /// <summary>
    /// Builds a clean archive filename for an album (e.g. <c>Artist - Album.zip</c>).
    /// </summary>
    internal static string ForAlbumArchive(string? artist, string? title)
    {
        var cleanArtist = artist?.Trim();
        var cleanTitle = title?.Trim();
        var raw = !string.IsNullOrEmpty(cleanArtist) && !string.IsNullOrEmpty(cleanTitle)
            ? $"{cleanArtist} - {cleanTitle}"
            : !string.IsNullOrEmpty(cleanTitle)
                ? cleanTitle
                : "album";
        return SanitizeStem(raw, "album") + ".zip";
    }

    /// <summary>
    /// Builds a clean download filename for a playlist export (<c>.zip</c>, <c>.m3u8</c>, or <c>.csv</c>).
    /// </summary>
    internal static string ForPlaylistExport(string? playlistName, string extension) =>
        SanitizeStem(playlistName, "playlist") + NormalizeExtension(extension);

    /// <summary>
    /// Produces a unique, flat, sanitized ZIP entry name (never containing directory traversal or host paths).
    /// </summary>
    internal static string UniqueZipEntryName(
        int oneBasedIndex,
        int? trackNumber,
        string? artist,
        string? title,
        string? fileName,
        string? extension,
        bool includeArtist,
        HashSet<string> usedNames)
    {
        var ext = NormalizeExtension(extension);
        var number = trackNumber is > 0 ? trackNumber.Value : oneBasedIndex;
        var cleanTitle = title?.Trim();
        var cleanArtist = includeArtist ? artist?.Trim() : null;

        string rawStem;
        if (!string.IsNullOrEmpty(cleanTitle))
        {
            rawStem = !string.IsNullOrEmpty(cleanArtist)
                ? $"{number:D2} - {cleanArtist} - {cleanTitle}"
                : $"{number:D2} - {cleanTitle}";
        }
        else if (!string.IsNullOrWhiteSpace(fileName))
        {
            rawStem = $"{number:D2} - {Path.GetFileNameWithoutExtension(fileName)}";
        }
        else
        {
            rawStem = $"{number:D2} - track";
        }

        var stem = SanitizeStem(rawStem, $"{number:D2} - track");
        var candidate = stem + ext;
        if (usedNames.Add(candidate))
            return candidate;

        for (var n = 2; ; n++)
        {
            var suffixed = $"{stem} ({n}){ext}";
            if (usedNames.Add(suffixed))
                return suffixed;
        }
    }

    internal static string MimeTypeForExtension(string? extension) =>
        NormalizeExtension(extension) switch
        {
            ".mp3" => "audio/mpeg",
            ".flac" => "audio/flac",
            ".ogg" => "audio/ogg",
            // An .opus file is Ogg Opus, whose media type is audio/ogg (RFC 7845); audio/opus names
            // the RTP payload, which a browser choosing a decoder from this header may not accept.
            ".opus" => "audio/ogg",
            ".m4a" => "audio/mp4",
            ".aac" => "audio/aac",
            ".wav" => "audio/wav",
            ".wma" => "audio/x-ms-wma",
            _ => "application/octet-stream",
        };
}
