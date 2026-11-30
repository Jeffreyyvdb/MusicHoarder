using System.Net;
using System.Text;
using System.Web;
using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class LrcLibServicePropertyTests
{
    private static readonly HashSet<string> SeparatorWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "x", "ft", "feat", "featuring", "with",
    };

    private static readonly Gen<string> Name = Gen.Select(
        Gen.Char['A', 'Z'],
        Gen.String[Gen.Char['a', 'z'], 3, 8],
        (head, tail) => head + tail)
        .Where(w => !SeparatorWords.Contains(w));

    private static readonly Gen<string> CreditSeparator = Gen.OneOf(", ", " & ", " x ", " feat. ", "; ");

    [Fact]
    [Trait("Regression", "#267")]
    public void Lyrics_filed_under_the_primary_artist_are_found_for_a_combined_credit()
    {
        Gen.Select(Name, CreditSeparator, Name, Name, Gen.Bool)
            .Sample((primary, separator, guest, title, onlySearchKnowsIt) =>
            {
                var handler = new LrcLib(primary, title, onlySearchKnowsIt);
                using var http = new HttpClient(handler) { BaseAddress = new Uri("https://lrclib.net/") };
                var service = new LrcLibService(http, NullLogger<LrcLibService>.Instance);

                var result = service.FetchLyricsAsync(Song(title, primary + separator + guest)).GetAwaiter().GetResult();

                Assert.NotNull(result);
                Assert.Equal("[00:01.00] words", result!.SyncedLyrics);
            });
    }

    private static SongMetadata Song(string title, string artist) => new()
    {
        SourcePath = $"/s/{title}.flac",
        FileName = $"{title}.flac",
        Extension = ".flac",
        FileSizeBytes = 1_000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = title,
        Artist = artist,
        DurationSeconds = 200,
    };

    /// <summary>An LRCLIB that holds one entry, indexed under its primary artist only.</summary>
    private sealed class LrcLib(string artist, string title, bool onlySearchKnowsIt) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var isSearch = request.RequestUri.AbsolutePath.EndsWith("/search", StringComparison.Ordinal);
            var hit = query["artist_name"] == artist && query["track_name"] == title;
            var entry = $$"""
                {"id":7,"trackName":"{{title}}","artistName":"{{artist}}","instrumental":false,
                 "duration":200,"plainLyrics":"words","syncedLyrics":"[00:01.00] words"}
                """;

            var response = isSearch
                ? Json(hit ? $"[{entry}]" : "[]")
                : hit && !onlySearchKnowsIt ? Json(entry) : new HttpResponseMessage(HttpStatusCode.NotFound);
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}
