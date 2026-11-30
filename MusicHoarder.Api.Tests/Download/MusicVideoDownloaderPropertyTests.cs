using System.Text.Json;
using CsCheck;
using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

public class MusicVideoDownloaderPropertyTests
{
    private static readonly string[] VideoContainers = [".mp4", ".webm", ".mkv", ".mov"];

    // What a yt-dlp run leaves under its stem: format streams (<stem>.f137.mp4, <stem>.f140.m4a),
    // partial downloads, thumbnails, and the merged clip itself.
    private static readonly Gen<string> Leftover = Gen.OneOf(
        Gen.Select(Gen.Int[100, 400], Gen.OneOf(".mp4", ".m4a", ".webm", ".opus"), (format, ext) => $".f{format}{ext}"),
        Gen.Select(Gen.Int[100, 400], Gen.OneOf(".mp4", ".m4a", ".webm"), (format, ext) => $".f{format}{ext}.part"),
        Gen.OneOf(".m4a", ".opus", ".mp3", ".jpg", ".webp", ".mp4.part", ".temp.mp4", ".mp4", ".webm", ".MKV", ".mov"));

    [Fact]
    [Trait("Regression", "5ac7c8aa")]
    public void Only_a_merged_clip_named_exactly_after_the_stem_is_taken_as_the_video()
    {
        Leftover.HashSet[1, 6].Sample(suffixes =>
        {
            var directory = Directory.CreateTempSubdirectory("mh-video-prop-").FullName;
            try
            {
                const string stem = "0f8fad5b-d9cb-469f-a165-70867728950e";
                foreach (var suffix in suffixes)
                    File.WriteAllBytes(Path.Combine(directory, stem + suffix), [0]);

                var found = MusicVideoDownloader.LocateFinishedVideo(directory, stem);

                var clips = suffixes.Where(s => VideoContainers.Contains(s.ToLowerInvariant())).ToList();
                if (clips.Count == 0)
                {
                    Assert.Null(found);
                }
                else
                {
                    Assert.NotNull(found);
                    Assert.Contains(Path.GetFileName(found)[stem.Length..], clips);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    // A results-page row: a watchable video, or a channel, mix or playlist listed between them.
    private static readonly Gen<(bool IsVideo, Dictionary<string, object> Row)> ResultRow = Gen.Select(
        Gen.String[Gen.Char['a', 'z'], 11, 11],
        Gen.Int[0, 4],
        (id, kind) => kind switch
        {
            0 => (true, new Dictionary<string, object> { ["id"] = id, ["ie_key"] = "Youtube", ["_type"] = "url", ["title"] = id }),
            1 => (true, new Dictionary<string, object> { ["id"] = id, ["title"] = id }),
            2 => (false, new Dictionary<string, object> { ["id"] = "UC" + id, ["ie_key"] = "YoutubeTab", ["_type"] = "url", ["title"] = id }),
            3 => (false, new Dictionary<string, object> { ["id"] = "RD" + id, ["_type"] = "playlist", ["title"] = id }),
            _ => (false, new Dictionary<string, object> { ["id"] = "PL" + id, ["ie_key"] = "YoutubeTab", ["_type"] = "playlist", ["title"] = id }),
        });

    [Fact]
    [Trait("Regression", "#418")]
    public void Only_the_videos_of_an_unfiltered_results_page_become_candidates_in_page_order()
    {
        ResultRow.Array[0, 12].Sample(rows =>
        {
            var json = JsonSerializer.Serialize(new { entries = rows.Select(r => r.Row) });

            var candidates = MusicVideoDownloader.ParseFlatSearch(json);

            Assert.Equal(rows.Where(r => r.IsVideo).Select(r => (string)r.Row["id"]), candidates.Select(c => c.Id));
        });
    }

    private static readonly Gen<string> SongArtist = Gen.OneOf("Offset", "Kanye West", "Juice WRLD", "Pusha T", "Tyler, The Creator", "Clipse, Pusha T & Malice");

    private static readonly Gen<string> SongTitle = Gen.OneOf("Trickin'", "Stronger", "Hotline Bling", "Sicko Mode", "Grindin'", "Earfquake");

    private static readonly Gen<string> OtherArtist =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 2, 8], (head, tail) => head + tail);

    private static readonly Gen<string> ChannelSuffix = Gen.OneOf("", "VEVO", " - Topic", "Official", " Music");

    [Fact]
    [Trait("Regression", "#780")]
    public void A_video_whose_title_and_channel_name_none_of_the_songs_artists_never_ranks()
    {
        Gen.Select(SongArtist, SongTitle, OtherArtist, ChannelSuffix)
            .Where((artist, _, other, _) => !artist.Split([' ', ',', '&'], StringSplitOptions.RemoveEmptyEntries)
                .Any(word => word.Equals(other, StringComparison.OrdinalIgnoreCase)))
            .Sample((artist, title, other, channelSuffix) =>
            {
                var video = new MusicVideoDownloader.SearchCandidate("x", $"{other} - {title} (Official Music Video)", other + channelSuffix, 200);

                Assert.Empty(MusicVideoDownloader.RankCandidates([video], 200_000, MusicVideoDownloader.SongTarget.For(artist, title)));
            });
    }

    [Fact]
    [Trait("Regression", "#780")]
    public void The_same_video_from_the_songs_own_artist_ranks()
    {
        Gen.Select(SongArtist, SongTitle)
            .Sample((artist, title) =>
            {
                var lead = artist.Split(',')[0];
                var video = new MusicVideoDownloader.SearchCandidate("x", $"{lead} - {title} (Official Music Video)", lead + "VEVO", 200);

                Assert.Single(MusicVideoDownloader.RankCandidates([video], 200_000, MusicVideoDownloader.SongTarget.For(artist, title)));
            });
    }
}
