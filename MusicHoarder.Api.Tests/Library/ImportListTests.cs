using System.Text;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>What an uploaded list reads as, whoever wrote the file and however broken it is.</summary>
public sealed class ImportListTests
{
    private const string Id = "4uLU6hMCjMI75M1A2tKUQC";

    [Fact]
    public async Task A_spotify_library_file_lists_its_saved_tracks_and_ignores_the_rest()
    {
        var list = await Parse("YourLibrary.json", $$"""
            {
              "tracks": [
                { "artist": "Daft Punk", "album": "Discovery", "track": "One More Time", "uri": "spotify:track:{{Id}}" },
                { "artist": "Justice", "track": "Genesis" },
                { "artist": null, "track": "Nobody" },
                { "artist": 7, "track": true },
                "not an object",
                null
              ],
              "albums": [ { "artist": "X", "album": "Y" } ],
              "shows": [ { "name": "A podcast" } ]
            }
            """);

        Assert.False(list.IsOnePlaylist);
        Assert.Equal(4, list.SkippedCount);
        Assert.Equal(["One More Time", "Genesis"], list.Rows.Select(r => r.Title));
        Assert.Equal((Id, "Discovery", (string?)null), (list.Rows[0].SpotifyTrackId, list.Rows[0].Album, list.Rows[0].Playlist));
        Assert.Null(list.Rows[1].SpotifyTrackId);
    }

    [Fact]
    public async Task A_spotify_playlist_file_keeps_each_playlist_and_leaves_out_podcasts_and_local_files()
    {
        var list = await Parse("Playlist1.json", $$"""
            {
              "playlists": [
                { "name": "Road trip", "items": [
                  { "track": { "trackName": "One More Time", "artistName": "Daft Punk", "albumName": "Discovery", "trackUri": "spotify:track:{{Id}}" }, "episode": null, "localTrack": null },
                  { "track": null, "episode": { "name": "Ep 1" } },
                  { "track": null, "localTrack": { "uri": "spotify:local:a:b:c:1" } },
                  null
                ] },
                { "name": null, "items": [ { "track": { "trackName": "Genesis", "artistName": "Justice" } } ] },
                { "name": "Empty", "items": null },
                { }
              ]
            }
            """);

        Assert.Equal(3, list.SkippedCount);
        Assert.Equal(["Road trip", "Untitled playlist"], list.Rows.Select(r => r.Playlist));
        Assert.Equal(Id, list.Rows[0].SpotifyTrackId);
    }

    [Theory]
    [InlineData("""{ "albums": [] }""")]
    [InlineData("""[ 1, 2 ]""")]
    [InlineData("""{ "tracks": "many" }""")]
    [InlineData("""{ "tracks": [] }""")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task A_json_file_that_lists_no_songs_is_refused_with_a_reason(string json) =>
        Assert.False(string.IsNullOrWhiteSpace(await Refusal("x.json", json)));

    [Fact]
    public async Task Deeply_nested_json_is_refused_rather_than_walked()
    {
        var json = "{\"tracks\":" + new string('[', 100_000) + new string(']', 100_000) + "}";

        Assert.False(string.IsNullOrWhiteSpace(await Refusal("x.json", json)));
    }

    [Theory]
    [InlineData("Track name,Artist name,Album,Playlist name,Type,ISRC,Spotify - id", ",")]
    [InlineData("TITLE;ARTIST;ALBUM;PLAYLIST;TYPE;isrc;Spotify URI", ";")]
    [InlineData("Song\tArtist\tAlbum Name\tPlaylist Name\tType\tISRC\tSpotify Id", "\t")]
    public async Task A_csv_reads_the_same_whatever_its_tool_calls_the_columns(string header, string delimiter)
    {
        var row = string.Join(delimiter,
            "One More Time", "Daft Punk", "Discovery", "Road trip", "Playlist", "GB-DUW-00-00059", Id);

        var list = await Parse("export.csv", "\uFEFF" + header + "\r\n" + row + "\r\n\r\n");

        var parsed = Assert.Single(list.Rows);
        Assert.False(list.IsOnePlaylist);
        Assert.Equal(("Daft Punk", "One More Time", "Discovery", "Road trip"),
            (parsed.Artist, parsed.Title, parsed.Album, parsed.Playlist));
        Assert.Equal(("GBDUW0000059", Id), (parsed.Isrc, parsed.SpotifyTrackId));
    }

    [Fact]
    public async Task A_csv_field_may_hold_quotes_delimiters_and_line_breaks()
    {
        var list = await Parse("My Songs.csv",
            "Artist,Title,Duration\n\"Earth, Wind & Fire\",\"Say \"\"Yes\"\"\nAgain\",3:45\nAir,La Femme d'Argent,429000\nAir,Alpha,225\n\"Air\",\"never closed");

        Assert.True(list.IsOnePlaylist);
        Assert.Equal("My Songs", list.SuggestedName);
        Assert.Equal("Earth, Wind & Fire", list.Rows[0].Artist);
        Assert.Equal("Say \"Yes\" Again", list.Rows[0].Title);
        Assert.Equal([225_000, 429_000, 225_000, 0], list.Rows.Select(r => r.DurationMs));
        Assert.Equal("never closed", list.Rows[3].Title);
    }

    [Fact]
    public async Task A_csv_saved_as_utf16_text_is_read()
    {
        var bytes = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes("Name\tArtist\tAlbum\tTime\r\nJóga\tBjörk\tHomogenic\t306\r\n"))
            .ToArray();

        var outcome = await ImportLists.ParseAsync("apple.csv", new MemoryStream(bytes), new M3uPlaylistParser(), default);

        var row = Assert.Single(outcome.List!.Rows);
        Assert.Equal(("Björk", "Jóga", 306_000), (row.Artist, row.Title, row.DurationMs));
    }

    [Theory]
    [InlineData("Daft Punk,One More Time\n")]
    [InlineData("Artist,Album\nDaft Punk,Discovery\n")]
    [InlineData("colour,size\nred,4\n")]
    public async Task A_csv_without_a_title_and_an_artist_column_is_refused(string csv) =>
        Assert.Contains("column", await Refusal("x.csv", csv));

    [Fact]
    public async Task A_field_is_cut_to_what_its_column_holds()
    {
        var list = await Parse("x.csv", $"Artist,Title,ISRC,Spotify URL\n{new string('a', 100_000)},t,<script>,../../etc/passwd\n");

        var row = Assert.Single(list.Rows);
        Assert.Equal(ImportLists.MaxFieldLength, row.Artist.Length);
        Assert.Null(row.Isrc);
        Assert.Null(row.SpotifyTrackId);
    }

    [Fact]
    public async Task A_list_of_more_songs_than_an_import_takes_is_refused()
    {
        var csv = "Artist,Title\n" + string.Concat(Enumerable.Range(0, ImportLists.MaxRows + 1).Select(i => $"a,{i}\n"));

        Assert.Equal(ImportLists.TooManyRows, await Refusal("x.csv", csv));
    }

    [Theory]
    [InlineData(" \n")]
    [InlineData("\n")]
    [InlineData(" , \n")]
    public async Task A_csv_of_blank_lines_is_not_read_to_its_end(string line)
    {
        var csv = "Artist,Title\n" + string.Concat(Enumerable.Repeat(line, ImportLists.MaxRows + 1)) + "a,b\n";

        Assert.Equal(ImportLists.TooManyRows, await Refusal("x.csv", csv));
    }

    [Fact]
    public async Task A_file_of_more_playlists_than_an_import_makes_is_refused()
    {
        var numbers = Enumerable.Range(0, ImportLists.MaxPlaylists + 1).ToList();
        var csv = "Artist,Title,Playlist\n" + string.Concat(numbers.Select(i => $"a,b,list {i}\n"));
        var json = $$"""{ "playlists": [{{string.Join(',', numbers.Select(i => $$"""{ "name": "list {{i}}", "items": [] }"""))}}] }""";

        Assert.Equal(ImportLists.TooManyPlaylists, await Refusal("x.csv", csv));
        Assert.Equal(ImportLists.TooManyPlaylists, await Refusal("x.json", json));
    }

    [Theory]
    [InlineData("albums", false)]
    [InlineData("tracks", true)]
    public void A_spotify_file_of_the_largest_size_costs_little_memory(string property, bool tooManySongs)
    {
        var entries = string.Concat(Enumerable.Repeat("""{"artist":"","album":""},""", 450_000));
        var json = Encoding.UTF8.GetBytes($$"""{ "playlists": [], "{{property}}": [{{entries}}{}] }""");
        Assert.InRange(json.Length, 10_000_000, ImportLists.MaxFileSizeBytes);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var outcome = SpotifyExportParser.Parse(json);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(tooManySongs, outcome.ErrorMessage == ImportLists.TooManyRows);
        Assert.InRange(allocated, 0, 10_000_000);
    }

    [Fact]
    public async Task A_playlist_named_after_its_songs_still_names_them()
    {
        var list = await Parse("Playlist1.json",
            """{ "playlists": [ { "items": [ { "track": { "trackName": "Genesis", "artistName": "Justice" } } ], "name": "Late" } ] }""");

        Assert.Equal("Late", Assert.Single(list.Rows).Playlist);
    }

    [Theory]
    [InlineData("""{ "tracks": [ { "artist": "a", "track": "b" } ] } x""")]
    [InlineData("""{ "tracks": [ { "artist": "a", "track": "b" } ]""")]
    [InlineData("""{ "tracks": [ { "artist": "a", "track": "\ud800" } ] }""")]
    [InlineData("""{ "tr\udc00": 1, "tracks": [] }""")]
    public async Task A_broken_json_file_is_refused(string json) =>
        Assert.Equal("The file is not valid JSON.", await Refusal("x.json", json));

    [Fact]
    public async Task Binary_bytes_and_an_oversized_file_are_refused()
    {
        var binary = await ImportLists.ParseAsync(
            "x.csv", new MemoryStream([0x89, 0x50, 0x00, 0xFF]), new M3uPlaylistParser(), default);
        var huge = await ImportLists.ParseAsync(
            "x.json", new MemoryStream(new byte[ImportLists.MaxFileSizeBytes + 1]), new M3uPlaylistParser(), default);

        Assert.Null(binary.List);
        Assert.Contains("too large", huge.ErrorMessage);
    }

    [Theory]
    [InlineData("spotify:track:4uLU6hMCjMI75M1A2tKUQC")]
    [InlineData("https://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC?si=abc")]
    [InlineData("https://open.spotify.com/intl-de/track/4uLU6hMCjMI75M1A2tKUQC")]
    [InlineData("4uLU6hMCjMI75M1A2tKUQC")]
    public async Task A_spotify_track_is_known_from_an_id_a_uri_or_a_link(string value)
    {
        var list = await Parse("x.csv", $"Artist,Title,Spotify url\na,b,{value}\n");

        Assert.Equal(Id, list.Rows[0].SpotifyTrackId);
    }

    private static async Task<ImportList> Parse(string fileName, string content)
    {
        var outcome = await Outcome(fileName, content);
        Assert.Null(outcome.ErrorMessage);
        return outcome.List!;
    }

    private static async Task<string> Refusal(string fileName, string content)
    {
        var outcome = await Outcome(fileName, content);
        Assert.Null(outcome.List);
        return outcome.ErrorMessage!;
    }

    private static Task<ImportListOutcome> Outcome(string fileName, string content) =>
        ImportLists.ParseAsync(fileName, new MemoryStream(Encoding.UTF8.GetBytes(content)), new M3uPlaylistParser(), default);
}
