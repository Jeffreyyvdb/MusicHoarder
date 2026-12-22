using System.Globalization;
using System.Text;

namespace MusicHoarder.Api.Library;

/// <summary>One parsed track entry from an uploaded <c>.m3u</c> or <c>.m3u8</c> playlist.</summary>
public sealed record ParsedM3uEntry(
    int Index,
    string RawLocation,
    string NormalizedPath,
    IReadOnlyList<string> PathSegments,
    string FileName,
    string? ExtInfArtist,
    string? ExtInfTitle,
    int? DurationSeconds,
    string DisplayText);

/// <summary>Result of parsing a playlist stream.</summary>
public sealed record M3uParseResult(
    IReadOnlyList<ParsedM3uEntry> Entries,
    string? PlaylistTitle);

/// <summary>Either a parsed playlist or a user-facing validation error.</summary>
public sealed record M3uParseOutcome(
    M3uParseResult? Result,
    string? ErrorMessage)
{
    public bool IsSuccess => Result is not null && ErrorMessage is null;

    public static M3uParseOutcome Success(M3uParseResult result) => new(result, null);
    public static M3uParseOutcome Failure(string message) => new(null, message);
}

public interface IM3uPlaylistParser
{
    /// <summary>
    /// Validates and parses an <c>.m3u</c> or <c>.m3u8</c> stream without touching disk paths.
    /// Rejects binary payloads, empty playlists, oversized streams (&gt; 5 MB), and playlists with
    /// more than 2,000 entries.
    /// </summary>
    Task<M3uParseOutcome> ParseAsync(Stream stream, CancellationToken ct = default);
}

/// <summary>
/// Parses Extended-M3U (<c>#EXTM3U</c> / <c>#EXTINF</c>) and plain path-list <c>.m3u</c>/<c>.m3u8</c>
/// streams. Pure string parsing — never resolves or reads file paths on the server's disk.
/// </summary>
public sealed class M3uPlaylistParser : IM3uPlaylistParser
{
    public const int MaxFileSizeBytes = 5 * 1024 * 1024;
    public const int MaxEntries = 2000;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static readonly string[] AllowedExtensions = [".m3u", ".m3u8"];

    public static bool IsSupportedExtension(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        var ext = Path.GetExtension(fileName.Trim());
        return AllowedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<M3uParseOutcome> ParseAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var totalRead = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
                break;
            totalRead += read;
            if (totalRead > MaxFileSizeBytes)
                return M3uParseOutcome.Failure("Playlist file is too large (maximum 5 MB).");
            buffer.Write(chunk, 0, read);
        }

        if (totalRead == 0)
            return M3uParseOutcome.Failure("The uploaded playlist file is empty.");

        var bytes = buffer.GetBuffer().AsSpan(0, totalRead);
        var start = HasUtf8Bom(bytes) ? 3 : 0;
        var payload = bytes[start..];

        if (payload.Length == 0)
            return M3uParseOutcome.Failure("The uploaded playlist file is empty.");

        if (LooksLikeBinary(payload))
            return M3uParseOutcome.Failure("The uploaded file does not appear to be a valid text M3U playlist.");

        string text;
        try
        {
            text = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return M3uParseOutcome.Failure("The uploaded file is not valid UTF-8 text.");
        }

        return ParseText(text);
    }

    public static M3uParseOutcome ParseText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return M3uParseOutcome.Failure("The uploaded playlist file is empty.");

        var entries = new List<ParsedM3uEntry>();
        string? playlistTitle = null;
        PendingExtInf? pendingExtInf = null;

        using var reader = new StringReader(text);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    pendingExtInf = ParseExtInf(line["#EXTINF:".Length..]);
                }
                else if (line.StartsWith("#PLAYLIST:", StringComparison.OrdinalIgnoreCase))
                {
                    var title = line["#PLAYLIST:".Length..].Trim();
                    if (title.Length > 0 && playlistTitle is null)
                        playlistTitle = title;
                }
                // Ignore #EXTM3U and other comment/directive lines.
                continue;
            }

            if (entries.Count >= MaxEntries)
                return M3uParseOutcome.Failure($"Playlist has too many entries (maximum {MaxEntries:N0}).");

            var (normalizedPath, segments, fileName) = NormalizeLocation(line);
            var extInf = pendingExtInf;
            pendingExtInf = null;

            var displayText = BuildDisplayText(extInf, fileName, line);
            entries.Add(new ParsedM3uEntry(
                Index: entries.Count,
                RawLocation: line,
                NormalizedPath: normalizedPath,
                PathSegments: segments,
                FileName: fileName,
                ExtInfArtist: extInf?.Artist,
                ExtInfTitle: extInf?.Title,
                DurationSeconds: extInf?.DurationSeconds,
                DisplayText: displayText));
        }

        if (entries.Count == 0)
            return M3uParseOutcome.Failure("This playlist file does not contain any tracks.");

        return M3uParseOutcome.Success(new M3uParseResult(entries, playlistTitle));
    }

    private sealed record PendingExtInf(string? Artist, string? Title, int? DurationSeconds, string? RawLabel);

    private static PendingExtInf ParseExtInf(string body)
    {
        var commaIndex = body.IndexOf(',');
        string durationPart;
        string? labelPart;
        if (commaIndex >= 0)
        {
            durationPart = body[..commaIndex].Trim();
            labelPart = body[(commaIndex + 1)..].Trim();
        }
        else
        {
            durationPart = body.Trim();
            labelPart = null;
        }

        // Duration may be followed by space-delimited key="value" attributes in extended M3U.
        var spaceIndex = durationPart.IndexOf(' ');
        if (spaceIndex >= 0)
            durationPart = durationPart[..spaceIndex];

        int? durationSeconds = null;
        if (double.TryParse(durationPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSeconds)
            && parsedSeconds > 0
            && parsedSeconds < int.MaxValue)
        {
            durationSeconds = (int)Math.Round(parsedSeconds, MidpointRounding.AwayFromZero);
        }

        string? artist = null;
        string? title = null;
        if (!string.IsNullOrWhiteSpace(labelPart))
        {
            var sepIndex = labelPart.IndexOf(" - ", StringComparison.Ordinal);
            if (sepIndex > 0)
            {
                var a = labelPart[..sepIndex].Trim();
                var t = labelPart[(sepIndex + 3)..].Trim();
                if (a.Length > 0 && t.Length > 0)
                {
                    artist = a;
                    title = t;
                }
                else
                {
                    title = labelPart;
                }
            }
            else
            {
                title = labelPart;
            }
        }

        return new PendingExtInf(artist, title, durationSeconds, string.IsNullOrWhiteSpace(labelPart) ? null : labelPart);
    }

    private static (string NormalizedPath, IReadOnlyList<string> Segments, string FileName) NormalizeLocation(string rawLocation)
    {
        var value = rawLocation.Trim();

        // Strip file:// URI prefix (common in VLC/iTunes/Jellyfin exports) and percent-decode safely.
        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            value = value["file://".Length..];
            if (value.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase))
                value = value["localhost".Length..];
            try
            {
                value = Uri.UnescapeDataString(value);
            }
            catch (UriFormatException)
            {
                // Keep raw value if percent-encoding is malformed.
            }
        }

        var segments = SplitNormalizedPathSegments(value);
        var normalizedPath = string.Join('/', segments);
        var fileName = segments.Count > 0 ? segments[^1] : string.Empty;
        return (normalizedPath, segments, fileName);
    }

    /// <summary>
    /// Splits a Windows or Unix path into clean segments, dropping empty parts, drive letters
    /// (e.g. <c>C:</c>), and relative dot segments (<c>.</c>, <c>..</c>).
    /// </summary>
    public static IReadOnlyList<string> SplitNormalizedPathSegments(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return [];

        var unified = path.Trim().Replace('\\', '/');
        var rawParts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new List<string>(rawParts.Length);
        for (var i = 0; i < rawParts.Length; i++)
        {
            var part = rawParts[i].Trim();
            if (part.Length == 0 || part == "." || part == "..")
                continue;
            // Skip Windows drive letter prefix like "C:" when it's the first segment.
            if (i == 0 && part.Length == 2 && char.IsAsciiLetter(part[0]) && part[1] == ':')
                continue;
            segments.Add(part);
        }
        return segments;
    }

    private static string BuildDisplayText(PendingExtInf? extInf, string fileName, string rawLocation)
    {
        if (!string.IsNullOrWhiteSpace(extInf?.RawLabel))
            return extInf.RawLabel;
        if (!string.IsNullOrWhiteSpace(fileName))
            return fileName;
        return rawLocation;
    }

    private static bool HasUtf8Bom(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    private static bool LooksLikeBinary(ReadOnlySpan<byte> payload)
    {
        // Reject NUL bytes and disallowed C0 control bytes (anything < 0x20 except HT, LF, FF, CR).
        foreach (var b in payload)
        {
            if (b == 0x00)
                return true;
            if (b < 0x20 && b is not (byte)'\t' and not (byte)'\n' and not (byte)'\f' and not (byte)'\r')
                return true;
        }
        return false;
    }
}
