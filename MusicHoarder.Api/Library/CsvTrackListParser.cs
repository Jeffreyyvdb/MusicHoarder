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

    public static ImportListOutcome Parse(string text, string? suggestedName)
    {
        var start = 0;
        var delimiter = '\0';
        // Excel's own hint line.
        if (text.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && text.Length > 5 && text[5] is '\r' or '\n')
        {
            delimiter = text[4];
            start = 5;
        }
        if (delimiter == '\0')
            delimiter = DetectDelimiter(text);

        using var records = Records(text, start, delimiter).GetEnumerator();
        if (!records.MoveNext())
            return ImportListOutcome.Failure(NoHeader);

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
        while (records.MoveNext())
        {
            var record = records.Current;
            if (record.TrueForAll(string.IsNullOrWhiteSpace))
                continue;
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
                return ImportListOutcome.Failure($"This file has too many playlists (maximum {ImportLists.MaxPlaylists}).");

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

    private static char DetectDelimiter(string text)
    {
        int commas = 0, semicolons = 0, tabs = 0;
        var quoted = false;
        foreach (var c in text)
        {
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
    private static IEnumerable<List<string>> Records(string text, int start, char delimiter)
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

        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"')
                    Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    Append('"');
                    i++;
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
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                if (record.Count == 0 && cell.Length == 0 && !cellStarted)
                    continue;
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
