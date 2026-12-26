using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Logging;

namespace MusicHoarder.Api.Catalog;

public interface IYouTubeMusicSearch
{
    /// <summary>
    /// The label's own upload of <paramref name="track"/>, or null when YouTube Music has none that is surely
    /// it, or did not answer: the caller then searches YouTube itself.
    /// </summary>
    Task<CatalogVideo?> FindAsync(DeezerCatalogTrack track, IReadOnlySet<string> rejected, CancellationToken ct);
}

/// <summary>
/// YouTube Music's song search: the studio recordings labels deliver, with their length and an explicit
/// mark, where YouTube's own search leads with music videos and lyric uploads. The endpoint is the one
/// its web page uses and is undocumented, so every failure here is "no answer". It is asked without cookies.
/// </summary>
public sealed class YouTubeMusicSearch(CatalogHttpClient http, ILogger<YouTubeMusicSearch> logger) : IYouTubeMusicSearch
{
    internal const string Endpoint = "https://music.youtube.com/youtubei/v1/search?prettyPrint=false";
    private const string ClientVersion = "1.20261201.01.00";
    /// <summary>The page's "Songs" filter.</summary>
    private const string SongsOnly = "EgWKAQIIAWoKEAkQBRAKEAMQBA%3D%3D";
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    /// <summary>How far a label's upload runs from the length Deezer gives for the same recording.</summary>
    private const double SameLengthSeconds = 5;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    internal sealed record Song(string VideoId, string Title, string Artists, int DurationSeconds, bool Explicit);

    public async Task<CatalogVideo?> FindAsync(DeezerCatalogTrack track, IReadOnlySet<string> rejected, CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(Budget);
            using var response = await http.Client.SendAsync(
                Request($"{track.Artist} {track.Title}"), HttpCompletionOption.ResponseHeadersRead, budget.Token);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(budget.Token);
            var bytes = await CatalogHttp.ReadCappedAsync(body, MaxResponseBytes, budget.Token);
            return bytes is null ? null : Pick(Parse(bytes), track, rejected);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "YouTube Music did not answer for catalog track {DeezerId}", LogSanitizer.ForLog(track.Id));
            return null;
        }
    }

    private static HttpRequestMessage Request(string query) => new(HttpMethod.Post, Endpoint)
    {
        Content = JsonContent.Create(new
        {
            context = new { client = new { clientName = "WEB_REMIX", clientVersion = ClientVersion, hl = "en" } },
            query,
            @params = SongsOnly,
        }),
    };

    /// <summary>
    /// The first song that is <paramref name="track"/> by the downloader's own rules (<see cref="YtDlpSearch.Pick"/>)
    /// and also runs its length. An explicit track takes only an upload marked explicit: its clean edit has
    /// the same title, artist and length.
    /// </summary>
    internal static CatalogVideo? Pick(IEnumerable<Song> songs, DeezerCatalogTrack track, IReadOnlySet<string> rejected)
    {
        if (track.DurationMs <= 0)
            return null;

        var request = CatalogAudioResolver.RequestFor(track, rejected);
        var candidates = songs
            .Where(s => (s.Explicit || !track.Explicit) && Math.Abs(s.DurationSeconds - (track.DurationMs / 1000.0)) <= SameLengthSeconds)
            .Select(s => new MusicVideoDownloader.SearchCandidate(s.VideoId, $"{s.Artists} - {s.Title}", s.Artists, s.DurationSeconds));
        return YtDlpSearch.Pick(candidates, request).Picked is { } picked
            ? new CatalogVideo(picked.Id, picked.Title, (int)(picked.DurationSeconds!.Value * 1000))
            : null;
    }

    /// <summary>The songs in a search answer, in order. One without a video id cannot be played from here and is left out.</summary>
    internal static List<Song> Parse(byte[] json)
    {
        var songs = new List<Song>();
        foreach (var row in Descendants(JsonNode.Parse(json), "musicResponsiveListItemRenderer"))
        {
            // Columns: the title, then "Artist • Album • 2:57" with each part and separator a run of its own.
            var columns = row["flexColumns"]?.AsArray()
                .Select(c => c?["musicResponsiveListItemFlexColumnRenderer"]?["text"]?["runs"]?.AsArray()
                    .Select(run => run?["text"]?.GetValue<string>() ?? "") ?? [])
                .Select(runs => string.Concat(runs))
                .ToList();
            if (row["playlistItemData"]?["videoId"]?.GetValue<string>() is not { Length: > 0 } videoId || columns is not { Count: >= 2 })
                continue;

            var facts = columns[1].Split(" • ");
            if (facts.Length < 2 || ParseLength(facts[^1]) is not { } seconds)
                continue;

            var isExplicit = Descendants(row["badges"], "icon")
                .Any(icon => icon["iconType"]?.GetValue<string>() == "MUSIC_EXPLICIT_BADGE");
            songs.Add(new Song(videoId, columns[0], facts[0], seconds, isExplicit));
        }
        return songs;
    }

    private static int? ParseLength(string text)
    {
        var total = 0;
        var parts = text.Trim().Split(':');
        if (parts.Length is < 2 or > 3)
            return null;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > 999)
                return null;
            total = (total * 60) + value;
        }
        return total;
    }

    /// <summary>Every object under a property of this name, wherever the page's layout has put it.</summary>
    private static IEnumerable<JsonNode> Descendants(JsonNode? node, string name) => node switch
    {
        JsonObject obj => obj.SelectMany(p => p.Key == name && p.Value is JsonObject found ? [found] : Descendants(p.Value, name)),
        JsonArray array => array.SelectMany(item => Descendants(item, name)),
        _ => [],
    };
}
