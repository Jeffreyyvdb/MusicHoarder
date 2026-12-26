using System.Globalization;
using System.Text;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Reads a list of songs saved as CSV, as Apple Music tools, Tidal, Soundiiz and TuneMyMusic export
/// it: quoted fields (with line breaks), a comma, semicolon or tab between them, and a header row whose
/// column names and order differ between tools.
/// </summary>
public static class CsvTrackListParser
{
    private const int MaxColumns = 100;
    private const int MaxCellLength = 2048;

    private const string NoHeader =
        "The first line of a CSV file must name its columns, with at least a title column (\"Track name\" or \"Title\") "
        + "and an artist column (\"Artist name\" or \"Artist\").";

    private static readonly string[] TitleColumns = ["trackname", "title", "song", "songname", "songtitle", "tracktitle", "track", "name"];
    private static readonly string[] ArtistColumns = ["artistname", "artist", "artists", "artistnames", "songartist", "trackartist"];
    private static readonly string[] AlbumColumns = ["albumname", "album", "albumtitle"];
    private static readonly string[] PlaylistColumns = ["playlistname", "playlist"];
    private static readonly string[] IsrcColumns = ["isrc"];
    private static readonly string[] SpotifyColumns =
        ["spotifyid", "spotifytrackid", "spotifyuri", "spotifytrackuri", "spotifyurl", "spotifytrackurl", "trackuri", "uri", "url"];
    private static readonly string[] DurationColumns =
        ["durationms", "trackdurationms", "duration", "trackduration", "durationseconds", "totaltime", "time", "length"];

    /// <summary>
    /// Reads the file from the start each time <paramref name="open"/> is called, and stops at the limits,
    /// so a large file is never held as text.
    /// </summary>
    public static ImportListOutcome Parse(Func<TextReader> open, string? suggestedName)
    {
        using var text = open();
        // Excel's own hint line.
        var hint = new char[6];
        var hinted = text.ReadBlock(hint) == hint.Length
            && hint.AsSpan().StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && hint[5] is '\r' or '\n';
        using var body = hinted ? text : open();
        var delimiter = hinted ? hint[4] : DetectDelimiter(open);

        using var records = Records(body, delimiter).GetEnumerator();
        var blank = 0;

        // False at the end of the file, or past as many blank lines as an import takes songs.
        bool Next()
        {
            while (records.MoveNext())
            {
                if (!records.Current.TrueForAll(string.IsNullOrWhiteSpace))
                    return true;
                if (++blank > ImportLists.MaxRows)
                    return false;
            }
            return false;
        }

        if (!Next())
            return ImportListOutcome.Failure(blank > ImportLists.MaxRows ? ImportLists.TooManyRows : NoHeader);

        var headers = records.Current.Select(Fold).ToList();
        var title = Column(headers, TitleColumns);
        var artist = Column(headers, ArtistColumns);
        if (title < 0 || artist < 0)
            return ImportListOutcome.Failure(NoHeader);
        var album = Column(headers, AlbumColumns);
        var playlist = Column(headers, PlaylistColumns);
        var isrc = Column(headers, IsrcColumns);
        var spotify = Column(headers, SpotifyColumns);
        var duration = Column(headers, DurationColumns);
        var durationInMs = duration >= 0 && headers[duration].EndsWith("ms", StringComparison.Ordinal);

        var rows = new List<ImportRow>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        while (Next())
        {
            var record = records.Current;
            if (rows.Count + skipped >= ImportLists.MaxRows)
                return ImportListOutcome.Failure(ImportLists.TooManyRows);

            string? Cell(int column) => column >= 0 && column < record.Count ? record[column] : null;
            if (ImportLists.Clean(Cell(artist)) is not { } cleanArtist || ImportLists.Clean(Cell(title)) is not { } cleanTitle)
            {
                skipped++;
                continue;
            }

            var list = ImportLists.Clean(Cell(playlist), ImportLists.MaxPlaylistNameLength);
            if (list is not null && names.Add(list) && names.Count > ImportLists.MaxPlaylists)
                return ImportListOutcome.Failure(ImportLists.TooManyPlaylists);

            rows.Add(new ImportRow(
                rows.Count,
                list,
                cleanArtist,
                cleanTitle,
                ImportLists.Clean(Cell(album)),
                ImportLists.CleanIsrc(Cell(isrc)),
                SpotifyTrackIds.From(Cell(spotify)),
                Milliseconds(Cell(duration), durationInMs),
                $"{cleanArtist} - {cleanTitle}"));
        }

        if (blank > ImportLists.MaxRows)
            return ImportListOutcome.Failure(ImportLists.TooManyRows);

        var onePlaylist = names.Count == 0;
        return ImportListOutcome.Success(new ImportList(
            rows, onePlaylist ? suggestedName ?? "Imported Playlist" : null, onePlaylist, skipped));
    }

    private static int Column(List<string> headers, string[] names)
    {
        foreach (var name in names)
        {
            var index = headers.IndexOf(name);
            if (index >= 0)
                return index;
        }
        return -1;
    }

    private static string Fold(string header) =>
        string.Concat(header.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    // "3:45", "1:02:03", 225 (seconds) or 225000 (milliseconds).
    private static int Milliseconds(string? value, bool inMs)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 16)
            return 0;

        double ms;
        if (text.Contains(':'))
        {
            double seconds = 0;
            foreach (var part in text.Split(':'))
            {
                if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                    return 0;
                seconds = (seconds * 60) + number;
            }
            ms = seconds * 1000;
        }
        else
        {
            if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                return 0;
            // No song is ten hours long, so a number that large counts milliseconds.
            ms = inMs || number > 36_000 ? number : number * 1000;
        }

        return ms is > 0 and <= 24 * 60 * 60 * 1000 ? (int)Math.Round(ms) : 0;
    }

    private static char DetectDelimiter(Func<TextReader> open)
    {
        using var text = open();
        int commas = 0, semicolons = 0, tabs = 0;
        var quoted = false;
        var blank = true;
        for (var next = text.Read(); next >= 0; next = text.Read())
        {
            var c = (char)next;
            // A blank line in front of the header has no delimiter to count.
            if (blank && c is '\r' or '\n')
                continue;
            blank &= char.IsWhiteSpace(c) && c != '\t';
            if (c == '"')
                quoted = !quoted;
            else if (quoted)
                continue;
            else if (c is '\r' or '\n')
                break;
            else if (c == ',')
                commas++;
            else if (c == ';')
                semicolons++;
            else if (c == '\t')
                tabs++;
        }

        if (tabs > commas && tabs > semicolons)
            return '\t';
        return semicolons > commas ? ';' : ',';
    }

    // RFC 4180, forgiving: a quote only opens a field at its start, and an unclosed one ends with the file.
    private static IEnumerable<List<string>> Records(TextReader text, char delimiter)
    {
        var record = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var cellStarted = false;

        void Append(char c)
        {
            if (cell.Length < MaxCellLength)
                cell.Append(c);
        }

        void EndCell()
        {
            if (record.Count < MaxColumns)
                record.Add(cell.ToString());
            cell.Clear();
            cellStarted = false;
        }

        for (var next = text.Read(); next >= 0; next = text.Read())
        {
            var c = (char)next;
            if (quoted)
            {
                if (c != '"')
                    Append(c);
                else if (text.Peek() == '"')
                {
                    Append('"');
                    text.Read();
                }
                else
                    quoted = false;
            }
            else if (c == '"' && !cellStarted)
            {
                quoted = true;
                cellStarted = true;
            }
            else if (c == delimiter)
                EndCell();
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && text.Peek() == '\n')
                    text.Read();
                EndCell();
                yield return record;
                record = [];
            }
            else
            {
                cellStarted = true;
                Append(c);
            }
        }

        if (record.Count > 0 || cell.Length > 0 || cellStarted)
        {
            EndCell();
            yield return record;
        }
    }
}
