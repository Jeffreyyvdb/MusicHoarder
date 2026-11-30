using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Download;

public class AlbumCompletionSweepPropertyTests
{
    private const string Artist = "Daft Punk";

    private static readonly string[] Editions =
        ["Discovery", "Discovery Collectors Edition", "Discovery Super Deluxe Edition", "Discovery Anniversary Edition"];

    private static readonly Gen<string[]> Tracklist =
        Gen.OneOf("Two", "Three", "Four", "Five", "Six").HashSet[1, 5].Select(titles => titles.Order().ToArray());

    [Fact]
    [Trait("Regression", "#465")]
    public Task A_track_shared_by_any_number_of_editions_is_queued_at_most_once() =>
        Gen.Int[2, 4].SelectMany(n => Tracklist.Array[n]).SampleAsync(async tracklists =>
        {
            await using var db = AlbumCompletionSweepTests.NewContext();
            for (var i = 0; i < tracklists.Length; i++)
            {
                AlbumCompletionSweepTests.AddCanonicalAlbum(db, Artist, Editions[i], ["One", .. tracklists[i]]);
                db.Songs.Add(AlbumCompletionSweepTests.Song($"/{i}.mp3", Artist, Editions[i], title: "One", track: 1));
            }
            await db.SaveChangesAsync();

            await AlbumCompletionSweepTests.CreateSweep(db).SweepAsync(CancellationToken.None);

            var queued = await db.WishlistItems.IgnoreQueryFilters().Select(w => w.Title).ToListAsync();
            Assert.Equal(queued.Distinct().Order(), queued.Order());
        });

    private enum Origin { LocalFile, Subscribed, SubscribedThenLiked, LikedSongs }

    private static readonly string[] AlbumTracks = ["One", "Two", "Three", "Four", "Five"];

    private static readonly Gen<WishlistSourceType> Subscription = Gen.OneOf(
        WishlistSourceType.Playlist, WishlistSourceType.SpotifyArchivePlaylist,
        WishlistSourceType.DeezerPlaylist, WishlistSourceType.YouTubePlaylist);

    [Fact]
    [Trait("Regression", "#756")]
    public Task An_album_is_filled_only_when_one_owned_track_is_there_for_more_than_a_playlist_subscription() =>
        Gen.Select(Gen.Enum<Origin>(), Subscription).Array[1, 4].SampleAsync(async owned =>
        {
            await using var db = AlbumCompletionSweepTests.NewContext();
            AlbumCompletionSweepTests.AddCanonicalAlbum(db, Artist, "Discovery", AlbumTracks);
            var songs = owned.Select((o, i) =>
            {
                var song = AlbumCompletionSweepTests.Song(
                    o.Item1 == Origin.LocalFile ? $"/src/{i}.mp3" : $"/downloads/{i}.mp3", Artist, "Discovery", AlbumTracks[i], i + 1);
                if (o.Item1 == Origin.SubscribedThenLiked)
                    song.LikedAtUtc = DateTime.UtcNow;
                db.Songs.Add(song);
                return song;
            }).ToList();
            await db.SaveChangesAsync();
            for (var i = 0; i < owned.Length; i++)
            {
                if (owned[i].Item1 is Origin.Subscribed or Origin.SubscribedThenLiked)
                    AlbumCompletionSweepTests.LinkToSource(db, songs[i], owned[i].Item2);
                else if (owned[i].Item1 == Origin.LikedSongs)
                    AlbumCompletionSweepTests.LinkToSource(db, songs[i], WishlistSourceType.LikedSongs);
            }
            await db.SaveChangesAsync();

            var result = await AlbumCompletionSweepTests.CreateSweep(db).SweepAsync(CancellationToken.None);

            var startsFill = owned.Any(o => o.Item1 != Origin.Subscribed);
            Assert.Equal(startsFill ? AlbumTracks.Length - owned.Length : 0, result.TracksQueued);
        });
}
