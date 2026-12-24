using System.Text.Json;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Reads the two files of Spotify's "download your data" that name songs: <c>YourLibrary.json</c>
/// (the saved tracks) and <c>Playlist*.json</c>. Albums, shows, episodes and local files are left out.
/// Every field may be missing, null or of another type.
/// </summary>
public static class SpotifyExportParser
{
    private const int MaxDepth = 16;

    private const string NotAnExport =
        "This is not a Spotify library or playlist file. Choose YourLibrary.json or a Playlist file from your Spotify data.";

    public static ImportListOutcome Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDepth });
        }
        catch (JsonException)
        {
            return ImportListOutcome.Failure("The file is not valid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            var tracks = Array(root, "tracks");
            var playlists = Array(root, "playlists");
            if (tracks is null && playlists is null)
                return ImportListOutcome.Failure(NotAnExport);

            var reader = new Reader();
            foreach (var track in tracks?.EnumerateArray() ?? default)
            {
                if (!reader.Add(null, Text(track, "artist"), Text(track, "track"), Text(track, "album"), Text(track, "uri")))
                    return ImportListOutcome.Failure(ImportLists.TooManyRows);
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var playlist in playlists?.EnumerateArray() ?? default)
            {
                var name = ImportLists.Clean(Text(playlist, "name"), ImportLists.MaxPlaylistNameLength) ?? "Untitled playlist";
                if (names.Add(name) && names.Count > ImportLists.MaxPlaylists)
                    return ImportListOutcome.Failure($"This file has too many playlists (maximum {ImportLists.MaxPlaylists}).");

                foreach (var item in Array(playlist, "items")?.EnumerateArray() ?? default)
                {
                    var track = Object(item, "track") ?? default;
                    if (!reader.Add(name, Text(track, "artistName"), Text(track, "trackName"), Text(track, "albumName"), Text(track, "trackUri")))
                        return ImportListOutcome.Failure(ImportLists.TooManyRows);
                }
            }

            return ImportListOutcome.Success(new ImportList(reader.Rows, SuggestedName: null, IsOnePlaylist: false, reader.Skipped));
        }
    }

    private sealed class Reader
    {
        public List<ImportRow> Rows { get; } = [];

        public int Skipped { get; private set; }

        /// <summary>False when the file has more entries than an import takes.</summary>
        public bool Add(string? playlist, string? artist, string? title, string? album, string? uri)
        {
            if (Rows.Count + Skipped >= ImportLists.MaxRows)
                return false;

            if (ImportLists.Clean(artist) is not { } cleanArtist || ImportLists.Clean(title) is not { } cleanTitle)
            {
                Skipped++;
                return true;
            }

            Rows.Add(new ImportRow(
                Rows.Count, playlist, cleanArtist, cleanTitle, ImportLists.Clean(album),
                Isrc: null, SpotifyTrackIds.From(uri), DurationMs: 0, $"{cleanArtist} - {cleanTitle}"));
            return true;
        }
    }

    private static JsonElement? Property(JsonElement element, string name, JsonValueKind kind) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value
            : null;

    private static JsonElement? Array(JsonElement element, string name) => Property(element, name, JsonValueKind.Array);

    private static JsonElement? Object(JsonElement element, string name) => Property(element, name, JsonValueKind.Object);

    private static string? Text(JsonElement element, string name) =>
        Property(element, name, JsonValueKind.String)?.GetString();
}
