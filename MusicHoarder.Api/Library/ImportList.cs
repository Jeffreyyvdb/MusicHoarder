using System.Text;
using MusicHoarder.Api.Matching;

namespace MusicHoarder.Api.Library;

/// <summary>One track of an uploaded list. Every value comes from the file and is already bounded.</summary>
/// <param name="Index">Position among the file's tracks; the id a preview and its import agree on.</param>
/// <param name="Playlist">The named list the track is on, when the file names its lists.</param>
/// <param name="M3u">The playlist line, for an M3U file, which is matched by path first.</param>
public sealed record ImportRow(
    int Index,
    string? Playlist,
    string Artist,
    string Title,
    string? Album,
    string? Isrc,
    string? SpotifyTrackId,
    int DurationMs,
    string DisplayText,
    ParsedM3uEntry? M3u = null);

/// <summary>A parsed upload: an M3U playlist, a CSV, or a file of a Spotify data export.</summary>
/// <param name="SuggestedName">The name to offer when <paramref name="IsOnePlaylist"/>.</param>
/// <param name="IsOnePlaylist">The whole file is one playlist, which the account names.</param>
/// <param name="SkippedCount">Entries that are not a song with an artist and a title (podcasts, local files, blanks).</param>
public sealed record ImportList(
    IReadOnlyList<ImportRow> Rows,
    string? SuggestedName,
    bool IsOnePlaylist,
    int SkippedCount);

/// <summary>Either a parsed list or a message for the person who uploaded it.</summary>
public sealed record ImportListOutcome(ImportList? List, string? ErrorMessage)
{
    public static ImportListOutcome Success(ImportList list) => new(list, null);
    public static ImportListOutcome Failure(string message) => new(null, message);
}

/// <summary>
/// The limits on an upload, shared by the list formats, and the one place that picks a parser.
/// </summary>
public static class ImportLists
{
    /// <summary>A Spotify data export's library or playlist file can be about 10 MB.</summary>
    public const int MaxFileSizeBytes = 12 * 1024 * 1024;

    /// <summary>The most songs one Spotify playlist holds, and far past what a file of them needs.</summary>
    public const int MaxRows = 10_000;

    /// <summary>The most named playlists one file may make.</summary>
    public const int MaxPlaylists = 500;

    /// <summary>The width of the wishlist's title, artist and album columns.</summary>
    public const int MaxFieldLength = 512;

    public const int MaxPlaylistNameLength = 200;

    public const string TooManyRows = "This file lists too many songs (maximum 10,000). Split it into smaller files.";

    public static readonly string TooManyPlaylists = $"This file has too many playlists (maximum {MaxPlaylists}).";

    public const string UnsupportedExtension = "Choose a .json, .csv, .m3u or .m3u8 file.";

    public static bool IsSupportedExtension(string? fileName) =>
        M3uPlaylistParser.IsSupportedExtension(fileName) || IsJson(fileName) || IsCsv(fileName);

    public static async Task<ImportListOutcome> ParseAsync(
        string fileName, Stream stream, IM3uPlaylistParser m3u, CancellationToken ct)
    {
        if (M3uPlaylistParser.IsSupportedExtension(fileName))
            return FromM3u(await m3u.ParseAsync(stream, ct), fileName);

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxFileSizeBytes)
                return ImportListOutcome.Failure("The file is too large (maximum 12 MB).");
            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
            return ImportListOutcome.Failure("The file is empty.");

        var outcome = IsJson(fileName)
            ? SpotifyExportParser.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))
            : ParseCsv(buffer, NameFrom(fileName));
        return outcome.List is { Rows.Count: 0 }
            ? ImportListOutcome.Failure("This file does not list any songs with an artist and a title.")
            : outcome;
    }

    /// <summary>Trims, drops control characters and cuts to <paramref name="max"/>; null when nothing is left.</summary>
    public static string? Clean(string? value, int max = MaxFieldLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var builder = new StringBuilder(Math.Min(value.Length, max));
        Span<char> chars = stackalloc char[2];
        foreach (var rune in value.AsSpan().Trim().EnumerateRunes())
        {
            if (builder.Length + rune.Utf16SequenceLength > max)
                break;
            if (Rune.IsControl(rune))
                builder.Append(' ');
            else
                builder.Append(chars[..rune.EncodeToUtf16(chars)]);
        }
        var cleaned = builder.ToString().Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    public static string? CleanIsrc(string? value)
    {
        var isrc = ProviderIdentity.NormalizeIsrc(value);
        return isrc.Length == 12 && isrc.All(char.IsAsciiLetterOrDigit) ? isrc : null;
    }

    private static ImportListOutcome FromM3u(M3uParseOutcome parsed, string fileName)
    {
        if (parsed.Result is not { } result)
            return ImportListOutcome.Failure(parsed.ErrorMessage ?? "Could not parse playlist file.");

        var rows = result.Entries.Select(e => new ImportRow(
            e.Index,
            Playlist: null,
            Clean(e.ExtInfArtist) ?? "",
            Clean(e.ExtInfTitle) ?? "",
            Album: null,
            Isrc: null,
            SpotifyTrackId: null,
            e.DurationSeconds is { } seconds and <= 24 * 60 * 60 ? seconds * 1000 : 0,
            e.DisplayText,
            e)).ToList();
        var name = Clean(result.PlaylistTitle, MaxPlaylistNameLength) ?? NameFrom(fileName) ?? "Imported Playlist";
        return ImportListOutcome.Success(new ImportList(rows, name, IsOnePlaylist: true, SkippedCount: 0));
    }

    private static string? NameFrom(string fileName) =>
        Clean(Path.GetFileNameWithoutExtension(fileName), MaxPlaylistNameLength);

    // UTF-16 is what Apple Music and Excel write when saving a list as text; its byte order mark says so.
    private static ImportListOutcome ParseCsv(MemoryStream file, string? suggestedName)
    {
        var bytes = file.GetBuffer();
        var length = (int)file.Length;
        var text = bytes.AsSpan(0, length);
        Encoding encoding = new UTF8Encoding(false, throwOnInvalidBytes: true);
        var start = 0;
        if (text.StartsWith(Encoding.UTF8.Preamble))
            start = 3;
        else if (text.StartsWith(Encoding.Unicode.Preamble) || text.StartsWith(Encoding.BigEndianUnicode.Preamble))
        {
            encoding = new UnicodeEncoding(bigEndian: text[0] == 0xFE, byteOrderMark: false, throwOnInvalidBytes: true);
            start = 2;
        }

        const string notText = "The file is not a text file.";
        if (encoding is UTF8Encoding && text.Contains((byte)0))
            return ImportListOutcome.Failure(notText);
        try
        {
            return CsvTrackListParser.Parse(
                () => new StreamReader(new MemoryStream(bytes, start, length - start), encoding, detectEncodingFromByteOrderMarks: false),
                suggestedName);
        }
        catch (DecoderFallbackException)
        {
            return ImportListOutcome.Failure(notText);
        }
    }

    private static bool IsJson(string? fileName) => HasExtension(fileName, ".json");

    private static bool IsCsv(string? fileName) => HasExtension(fileName, ".csv");

    private static bool HasExtension(string? fileName, string extension) =>
        string.Equals(Path.GetExtension(fileName?.Trim()), extension, StringComparison.OrdinalIgnoreCase);
}
