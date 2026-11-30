using CsCheck;
using Microsoft.EntityFrameworkCore;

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
}
