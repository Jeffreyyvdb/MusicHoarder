using System.Text;

namespace MusicHoarder.Api.Downloads;

/// <summary>One track row in a browser-exported CSV playlist (never includes server host paths).</summary>
internal sealed record CsvPlaylistTrack(
    int Position,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    int? TrackNumber,
    int? Year,
    int? DurationSeconds,
    string? Format,
    string? Isrc);

/// <summary>Builds RFC 4180 UTF-8 CSV exports for playlists without writing to server disk.</summary>
internal static class PlaylistCsvWriter
{
    private const string Header = "Position,Title,Artist,Album,AlbumArtist,TrackNumber,Year,DurationSeconds,Format,Isrc";

    internal static string BuildContent(IReadOnlyList<CsvPlaylistTrack> tracks)
    {
        var sb = new StringBuilder();
        sb.Append(Header);
        sb.Append("\r\n");

        foreach (var track in tracks)
        {
            sb.Append(track.Position);
            sb.Append(',');
            AppendField(sb, track.Title);
            sb.Append(',');
            AppendField(sb, track.Artist);
            sb.Append(',');
            AppendField(sb, track.Album);
            sb.Append(',');
            AppendField(sb, track.AlbumArtist);
            sb.Append(',');
            if (track.TrackNumber is > 0) sb.Append(track.TrackNumber.Value);
            sb.Append(',');
            if (track.Year is > 0) sb.Append(track.Year.Value);
            sb.Append(',');
            if (track.DurationSeconds is > 0) sb.Append(track.DurationSeconds.Value);
            sb.Append(',');
            AppendField(sb, track.Format);
            sb.Append(',');
            AppendField(sb, track.Isrc);
            sb.Append("\r\n");
        }

        return sb.ToString();
    }

    private static void AppendField(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return;

        var needsQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuotes)
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        foreach (var ch in value)
        {
            if (ch == '"')
                sb.Append("\"\"");
            else
                sb.Append(ch);
        }
        sb.Append('"');
    }
}
