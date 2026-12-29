using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;

namespace MusicHoarder.Api.Tests.Catalog;

public class YouTubeMusicSearchTests
{
    private static readonly HashSet<string> None = [];

    private static DeezerCatalogTrack Track(string artist, string title, int seconds, bool isExplicit = false) =>
        new("42", title, artist, "Album", null, null, seconds * 1000, null, Explicit: isExplicit);

    private static YouTubeMusicSearch.Song Song(string id, string title, string artists, int seconds, bool isExplicit = false) =>
        new(id, title, artists, seconds, isExplicit);

    /// <summary>One result row as YouTube Music sends it.</summary>
    private static string Row(string? videoId, string title, string facts, bool isExplicit = false) => $$"""
        { "musicResponsiveListItemRenderer": {
            {{(videoId is null ? "" : $"\"playlistItemData\": {{ \"videoId\": \"{videoId}\" }},")}}
            {{(isExplicit ? """ "badges": [{ "musicInlineBadgeRenderer": { "icon": { "iconType": "MUSIC_EXPLICIT_BADGE" } } }], """ : "")}}
            "flexColumns": [
              { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "{{title}}" }] } } },
              { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{{string.Join(", { \"text\": \" • \" }, ", facts.Split(" • ").Select(f => $"{{ \"text\": \"{f}\" }}"))}}] } } }
            ] } }
        """;

    private static byte[] Answer(params string[] rows) => Encoding.UTF8.GetBytes($$"""
        { "contents": { "tabbedSearchResultsRenderer": { "tabs": [{ "tabRenderer": { "content": { "sectionListRenderer": { "contents": [
          { "itemSectionRenderer": {} }, { "musicShelfRenderer": { "contents": [{{string.Join(",", rows)}}] } } ] } } } }] } } }
        """);

    [Fact]
    public void ReadsEachPlayableSong_WithItsLengthAndExplicitMark()
    {
        var songs = YouTubeMusicSearch.Parse(Answer(
            Row("H4RELGc9su8", "HUMBLE.", "Kendrick Lamar • DAMN. • 2:57", isExplicit: true),
            Row(null, "So Be It", "Clipse • 3:15"),
            Row("long", "Mix", "Someone • Album • 1:02:03"),
            Row("odd", "No length", "Someone • Album")));

        Assert.Equal(
            [Song("H4RELGc9su8", "HUMBLE.", "Kendrick Lamar", 177, true), Song("long", "Mix", "Someone", 3723)],
            songs);
    }

    [Fact]
    public void TakesTheRequestedRecording_NotAnotherSongVersionOrLength()
    {
        var track = Track("Stromae", "Papaoutai", 232);

        var picked = YouTubeMusicSearch.Pick(
        [
            Song("remix", "Papaoutai (Afro Soul Remix)", "Stromae", 232),
            Song("other-artist", "Papaoutai", "Somebody Else", 232),
            Song("other-song", "Alors on danse", "Stromae", 232),
            Song("extended", "Papaoutai", "Stromae", 290),
            Song("right", "Papaoutai", "Stromae", 233),
        ], track, None);

        Assert.Equal("right", picked?.Id);
        Assert.Equal(233_000, picked?.DurationMs);
    }

    [Fact]
    public void AnExplicitTrack_NeverPlaysAnUploadWithoutTheMark()
    {
        var track = Track("Kendrick Lamar", "HUMBLE.", 177, isExplicit: true);
        var clean = Song("clean", "HUMBLE.", "Kendrick Lamar", 177);

        Assert.Null(YouTubeMusicSearch.Pick([clean], track, None));
        Assert.Equal("explicit", YouTubeMusicSearch.Pick([clean, Song("explicit", "HUMBLE.", "Kendrick Lamar", 177, true)], track, None)?.Id);
    }

    [Fact]
    public void ARejectedVideo_IsPassedOver()
    {
        var track = Track("Coldplay", "Yellow", 267);
        YouTubeMusicSearch.Song[] songs = [Song("a", "Yellow", "Coldplay", 267), Song("b", "Yellow", "Coldplay", 266)];

        Assert.Equal("b", YouTubeMusicSearch.Pick(songs, track, new HashSet<string> { "a" })?.Id);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, "{\"contents\": [1, null]}")]
    public async Task AnAnswerThatIsNotAResultList_IsNoAnswer(HttpStatusCode status, string body)
    {
        var search = new YouTubeMusicSearch(
            FakeHandler.Client(new FakeHandler(_ => FakeHandler.Json(body, status))), NullLogger<YouTubeMusicSearch>.Instance);

        Assert.Null(await search.FindAsync(Track("Coldplay", "Yellow", 267), None, default));
    }
}
