using CsCheck;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Tests.Metadata;

namespace MusicHoarder.Api.Tests.Download;

public class YtDlpSearchPropertyTests
{
    private static readonly Gen<string> Title =
        CleanEditLabelPropertyTests.Word.Array[1, 3].Select(words => string.Join(' ', words));

    [Fact]
    [Trait("Regression", "#778")]
    public void The_pick_is_the_first_hit_that_is_not_a_labelled_clean_edit()
    {
        Gen.Select(CleanEditLabelPropertyTests.Word, Title, Gen.Select(Gen.Bool, CleanEditLabelPropertyTests.Label).Array[1, 5])
            .Sample((artist, title, hits) =>
            {
                var candidates = hits
                    .Select((hit, i) => new MusicVideoDownloader.SearchCandidate(
                        $"v{i}", hit.Item1 ? $"{artist} - {title} {hit.Item2}" : $"{artist} - {title} (Official Audio)", "channel", 200))
                    .ToList();

                var (picked, skipped) = YtDlpSearch.Pick(candidates, Request(artist, title));

                var firstOriginal = Array.FindIndex(hits, hit => !hit.Item1);
                Assert.Equal(firstOriginal < 0 ? null : candidates[firstOriginal], picked);
                Assert.Equal(firstOriginal < 0 ? candidates : candidates[..firstOriginal], skipped.Select(s => s.Candidate));
            });
    }

    [Fact]
    [Trait("Regression", "#778")]
    public void A_requested_clean_label_never_reaches_the_search_query()
    {
        Gen.Select(CleanEditLabelPropertyTests.Word, Title, CleanEditLabelPropertyTests.Label)
            .Sample((artist, title, label) =>
                Assert.Equal(YtDlpSearch.BuildQuery(Request(artist, title)), YtDlpSearch.BuildQuery(Request(artist, $"{title} {label}"))));
    }

    private static DownloadRequest Request(string artist, string title) =>
        new(artist, title, "Album", null, 200_000, "/tmp/unused", null);
}
