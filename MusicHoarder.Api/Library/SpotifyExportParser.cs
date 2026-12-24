using System.Text;
using System.Text.Json;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Reads the two files of Spotify's "download your data" that name songs: <c>YourLibrary.json</c>
/// (the saved tracks) and <c>Playlist*.json</c>. Albums, shows, episodes and local files are left out.
/// Every field may be missing, null or of another type. The file is read token by token and only up to the
/// limits, because a document of a file this size takes twenty times its size in memory.
/// </summary>
public static class SpotifyExportParser
{
    private const int MaxDepth = 16;

    private const string NotAnExport =
        "This is not a Spotify library or playlist file. Choose YourLibrary.json or a Playlist file from your Spotify data.";

    public static ImportListOutcome Parse(ReadOnlySpan<byte> json)
    {
        if (json.StartsWith(Encoding.UTF8.Preamble))
            json = json[3..];
        try
        {
            return Read(new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaxDepth }));
        }
        // The second is a string that is no text: bytes that are not UTF-8, or half of a \u pair.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return ImportListOutcome.Failure("The file is not valid JSON.");
        }
    }

    private static ImportListOutcome Read(Utf8JsonReader json)
    {
        var tracks = new Tracks();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isExport = false;

        json.Read();
        if (json.TokenType != JsonTokenType.StartObject)
            json.Skip();
        else
        {
            while (NextProperty(ref json) is { } property)
            {
                if (property is not ("tracks" or "playlists") || json.TokenType != JsonTokenType.StartArray)
                {
                    json.Skip();
                    continue;
                }

                isExport = true;
                while (NextItem(ref json))
                {
                    if (property == "tracks")
                    {
                        if (!tracks.Add(ReadTrack(ref json, "artist", "track", "album", "uri")))
                            return ImportListOutcome.Failure(ImportLists.TooManyRows);
                        continue;
                    }

                    var first = tracks.Rows.Count;
                    if (!ReadPlaylist(ref json, tracks, out var name))
                        return ImportListOutcome.Failure(ImportLists.TooManyRows);
                    name = ImportLists.Clean(name, ImportLists.MaxPlaylistNameLength) ?? "Untitled playlist";
                    if (names.Add(name) && names.Count > ImportLists.MaxPlaylists)
                        return ImportListOutcome.Failure(ImportLists.TooManyPlaylists);
                    // The name may come after the songs.
                    for (var i = first; i < tracks.Rows.Count; i++)
                        tracks.Rows[i] = tracks.Rows[i] with { Playlist = name };
                }
            }
        }
        // Refuses anything after the document.
        json.Read();

        return isExport
            ? ImportListOutcome.Success(new ImportList(tracks.Rows, SuggestedName: null, IsOnePlaylist: false, tracks.Skipped))
            : ImportListOutcome.Failure(NotAnExport);
    }

    /// <summary>False when the file has more entries than an import takes.</summary>
    private static bool ReadPlaylist(ref Utf8JsonReader json, Tracks tracks, out string? name)
    {
        name = null;
        if (json.TokenType != JsonTokenType.StartObject)
        {
            json.Skip();
            return true;
        }

        while (NextProperty(ref json) is { } property)
        {
            if (property == "name")
                name = Text(ref json);
            else if (property != "items" || json.TokenType != JsonTokenType.StartArray)
                json.Skip();
            else
            {
                while (NextItem(ref json))
                {
                    if (!tracks.Add(ReadItem(ref json)))
                        return false;
                }
            }
        }
        return true;
    }

    private static Track ReadItem(ref Utf8JsonReader json)
    {
        var track = default(Track);
        if (json.TokenType != JsonTokenType.StartObject)
        {
            json.Skip();
            return track;
        }

        while (NextProperty(ref json) is { } property)
        {
            if (property == "track")
                track = ReadTrack(ref json, "artistName", "trackName", "albumName", "trackUri");
            else
                json.Skip();
        }
        return track;
    }

    private static Track ReadTrack(ref Utf8JsonReader json, string artist, string title, string album, string uri)
    {
        var track = default(Track);
        if (json.TokenType != JsonTokenType.StartObject)
        {
            json.Skip();
            return track;
        }

        while (NextProperty(ref json) is { } property)
        {
            if (property == artist)
                track.Artist = Text(ref json);
            else if (property == title)
                track.Title = Text(ref json);
            else if (property == album)
                track.Album = Text(ref json);
            else if (property == uri)
                track.Uri = Text(ref json);
            else
                json.Skip();
        }
        return track;
    }

    private record struct Track(string? Artist, string? Title, string? Album, string? Uri);

    private sealed class Tracks
    {
        public List<ImportRow> Rows { get; } = [];

        public int Skipped { get; private set; }

        /// <summary>False when the file has more entries than an import takes.</summary>
        public bool Add(Track track)
        {
            if (Rows.Count + Skipped >= ImportLists.MaxRows)
                return false;

            if (ImportLists.Clean(track.Artist) is not { } artist || ImportLists.Clean(track.Title) is not { } title)
            {
                Skipped++;
                return true;
            }

            Rows.Add(new ImportRow(
                Rows.Count, Playlist: null, artist, title, ImportLists.Clean(track.Album),
                Isrc: null, SpotifyTrackIds.From(track.Uri), DurationMs: 0, $"{artist} - {title}"));
            return true;
        }
    }

    // Each of these leaves the reader on the last token of what it read.

    /// <summary>Moves to the next property's value and gives its name; null at the end of the object.</summary>
    private static string? NextProperty(ref Utf8JsonReader json)
    {
        json.Read();
        if (json.TokenType != JsonTokenType.PropertyName)
            return null;
        var name = json.GetString();
        json.Read();
        return name;
    }

    private static bool NextItem(ref Utf8JsonReader json)
    {
        json.Read();
        return json.TokenType != JsonTokenType.EndArray;
    }

    private static string? Text(ref Utf8JsonReader json)
    {
        if (json.TokenType == JsonTokenType.String)
            return json.GetString();
        json.Skip();
        return null;
    }
}
