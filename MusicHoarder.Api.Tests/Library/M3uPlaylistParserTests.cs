using System.Text;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public sealed class M3uPlaylistParserTests
{
    private readonly M3uPlaylistParser _parser = new();

    [Fact]
    public async Task Parses_extended_m3u8_with_bom_and_windows_and_unix_paths()
    {
        var content =
            "#EXTM3U\r\n" +
            "#PLAYLIST:Late Night Drive\r\n" +
            "#EXTINF:243,M83 - Midnight City\r\n" +
            "../M83/Hurry Up, We're Dreaming/02 Midnight City.flac\r\n" +
            "#EXTINF:258.4,Kavinsky - Nightcall\r\n" +
            "C:\\Users\\Alex\\Music\\Kavinsky\\OutRun\\01 Nightcall.mp3\r\n" +
            "#EXTINF:-1,HOME - Resonance\r\n" +
            "file:///srv/music/HOME/Odyssey/08%20Resonance.flac\r\n";

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(content))
            .ToArray();

        await using var stream = new MemoryStream(bytes);
        var outcome = await _parser.ParseAsync(stream);

        Assert.True(outcome.IsSuccess, outcome.ErrorMessage);
        var result = outcome.Result!;
        Assert.Equal("Late Night Drive", result.PlaylistTitle);
        Assert.Equal(3, result.Entries.Count);

        Assert.Equal("02 Midnight City.flac", result.Entries[0].FileName);
        Assert.Equal("M83/Hurry Up, We're Dreaming/02 Midnight City.flac", result.Entries[0].NormalizedPath);
        Assert.Equal("M83", result.Entries[0].ExtInfArtist);
        Assert.Equal("Midnight City", result.Entries[0].ExtInfTitle);
        Assert.Equal(243, result.Entries[0].DurationSeconds);

        Assert.Equal("01 Nightcall.mp3", result.Entries[1].FileName);
        Assert.Equal("Users/Alex/Music/Kavinsky/OutRun/01 Nightcall.mp3", result.Entries[1].NormalizedPath);
        Assert.Equal("Kavinsky", result.Entries[1].ExtInfArtist);
        Assert.Equal("Nightcall", result.Entries[1].ExtInfTitle);
        Assert.Equal(258, result.Entries[1].DurationSeconds);

        Assert.Equal("08 Resonance.flac", result.Entries[2].FileName);
        Assert.Equal("srv/music/HOME/Odyssey/08 Resonance.flac", result.Entries[2].NormalizedPath);
        Assert.Equal("HOME", result.Entries[2].ExtInfArtist);
        Assert.Equal("Resonance", result.Entries[2].ExtInfTitle);
        Assert.Null(result.Entries[2].DurationSeconds);
    }

    [Fact]
    public async Task Parses_plain_path_list_without_extm3u_header()
    {
        var content = "Artist A/Album 1/01 First.flac\n02 Second.mp3\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));

        var outcome = await _parser.ParseAsync(stream);

        Assert.True(outcome.IsSuccess);
        Assert.Null(outcome.Result!.PlaylistTitle);
        Assert.Equal(2, outcome.Result.Entries.Count);
        Assert.Equal("01 First.flac", outcome.Result.Entries[0].FileName);
        Assert.Null(outcome.Result.Entries[0].ExtInfArtist);
        Assert.Equal("02 Second.mp3", outcome.Result.Entries[1].FileName);
        Assert.Equal(["02 Second.mp3"], outcome.Result.Entries[1].PathSegments);
    }

    [Fact]
    public async Task Parses_extinf_with_attributes_and_title_only_label()
    {
        var content =
            "#EXTM3U\n" +
            "#EXTINF:195 tvg-id=\"abc\",Unknown Demo Track\n" +
            "/tmp/demo.mp3\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));

        var outcome = await _parser.ParseAsync(stream);

        Assert.True(outcome.IsSuccess);
        var entry = Assert.Single(outcome.Result!.Entries);
        Assert.Equal(195, entry.DurationSeconds);
        Assert.Null(entry.ExtInfArtist);
        Assert.Equal("Unknown Demo Track", entry.ExtInfTitle);
        Assert.Equal("Unknown Demo Track", entry.DisplayText);
    }

    [Fact]
    public async Task Rejects_binary_payload_with_nul_bytes()
    {
        var binary = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
        await using var stream = new MemoryStream(binary);

        var outcome = await _parser.ParseAsync(stream);

        Assert.False(outcome.IsSuccess);
        Assert.Contains("valid text M3U", outcome.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Rejects_invalid_utf8_bytes()
    {
        var invalidUtf8 = new byte[] { 0xFF, 0xFE, 0xFD };
        await using var stream = new MemoryStream(invalidUtf8);

        var outcome = await _parser.ParseAsync(stream);

        Assert.False(outcome.IsSuccess);
        Assert.Contains("UTF-8", outcome.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Rejects_empty_and_header_only_playlists()
    {
        await using var empty = new MemoryStream([]);
        var emptyOutcome = await _parser.ParseAsync(empty);
        Assert.False(emptyOutcome.IsSuccess);

        await using var headerOnly = new MemoryStream(Encoding.UTF8.GetBytes("#EXTM3U\n# just a comment\n\n"));
        var headerOutcome = await _parser.ParseAsync(headerOnly);
        Assert.False(headerOutcome.IsSuccess);
        Assert.Contains("does not contain any tracks", headerOutcome.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Rejects_payload_exceeding_max_file_size()
    {
        var oversized = new byte[M3uPlaylistParser.MaxFileSizeBytes + 1];
        Array.Fill(oversized, (byte)'a');
        await using var stream = new MemoryStream(oversized);

        var outcome = await _parser.ParseAsync(stream);

        Assert.False(outcome.IsSuccess);
        Assert.Contains("5 MB", outcome.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Rejects_playlist_exceeding_max_entries()
    {
        var sb = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i <= M3uPlaylistParser.MaxEntries; i++)
            sb.Append($"track-{i}.mp3\n");

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        var outcome = await _parser.ParseAsync(stream);

        Assert.False(outcome.IsSuccess);
        Assert.Contains("2,000", outcome.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("mix.m3u", true)]
    [InlineData("mix.M3U8", true)]
    [InlineData("mix.txt", false)]
    [InlineData("mix.pls", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Validates_supported_extensions(string? fileName, bool expected)
    {
        Assert.Equal(expected, M3uPlaylistParser.IsSupportedExtension(fileName));
    }
}
