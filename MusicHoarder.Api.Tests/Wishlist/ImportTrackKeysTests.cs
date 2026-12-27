using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Wishlist;

public class ImportTrackKeysTests
{
    private static readonly ImportTrackKeys AllKeys = new("url", "video", "spotify", "deezer", "isrc");

    private static WishlistItem Row(ImportTrackKeys keys, WishlistItemStatus status = WishlistItemStatus.Pending) => new()
    {
        SourceUrl = keys.SourceUrl,
        YouTubeVideoId = keys.YouTubeVideoId,
        SpotifyTrackId = keys.SpotifyTrackId,
        DeezerTrackId = keys.DeezerTrackId,
        Isrc = keys.VouchedIsrc,
        Status = status,
    };

    /// <summary>One of the 32 ways to have or lack each of the five keys; the ISRC is the highest bit.</summary>
    private static ImportTrackKeys Subset(int bits) => new(
        (bits & 1) != 0 ? "url" : null,
        (bits & 2) != 0 ? "video" : null,
        (bits & 4) != 0 ? "spotify" : null,
        (bits & 8) != 0 ? "deezer" : null,
        (bits & 16) != 0 ? "isrc" : null);

    // The keys are listed twice: once as an expression for the database, once for the rows it returns.
    // This fails when a key is missing from either.
    [Fact]
    public void The_query_and_the_choice_between_its_rows_agree_on_what_names_a_track()
    {
        for (var importBits = 0; importBits < 32; importBits++)
        {
            var import = Subset(importBits);
            var sharesAKey = import.SharesAKey().Compile();
            for (var rowBits = 0; rowBits < 32; rowBits++)
            {
                var row = Row(Subset(rowBits));
                var shared = importBits & rowBits;

                Assert.Equal(shared != 0, sharesAKey(row));
                if (shared != 0)
                    Assert.Equal(new ImportMatch(row, ByIsrcOnly: shared == 16), import.Match([row]));
            }
        }
    }

    [Fact]
    public void The_deezer_row_wins_then_a_named_row_then_the_isrc_row_in_any_order()
    {
        var byIsrc = Row(new(null, null, null, null, "isrc"));
        var bySpotify = Row(new(null, null, "spotify", null, null));
        var byDeezer = Row(new(null, null, null, "deezer", null));

        Assert.Same(byDeezer, AllKeys.Match([byIsrc, bySpotify, byDeezer]).Item);
        Assert.Same(byDeezer, AllKeys.Match([byDeezer, bySpotify, byIsrc]).Item);
        Assert.Same(bySpotify, AllKeys.Match([byIsrc, bySpotify]).Item);
        Assert.Same(bySpotify, AllKeys.Match([bySpotify, byIsrc]).Item);
    }

    [Fact]
    public void Only_an_isrc_match_whose_download_did_not_come_to_nothing_is_left_alone()
    {
        foreach (var status in Enum.GetValues<WishlistItemStatus>())
        {
            var item = new WishlistItem { Status = status };
            Assert.Equal(
                status is not (WishlistItemStatus.Failed or WishlistItemStatus.NotFound),
                new ImportMatch(item, ByIsrcOnly: true).LeavesTheRowAlone);
            Assert.False(new ImportMatch(item, ByIsrcOnly: false).LeavesTheRowAlone);
        }
    }

    [Fact]
    public void A_finished_download_with_no_song_is_gone_once_that_song_was_removed_or_is_long_overdue()
    {
        var finished = new WishlistItem { Status = WishlistItemStatus.Downloaded, UpdatedAtUtc = Now };
        var match = new ImportMatch(finished, ByIsrcOnly: true);

        Assert.False((match with { SongWasRemoved = true }).LeavesTheRowAlone);
        Assert.True((match with { SongWasRemoved = true }).SongIsGone(Now));
        Assert.False(match.SongIsGone(Now.AddMinutes(30)));
        Assert.True(match.SongIsGone(Now.AddHours(2)));
    }

    private static readonly DateTime Now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
}
