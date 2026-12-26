using Microsoft.Extensions.Caching.Memory;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Deezer;

namespace MusicHoarder.Api.Tests.Catalog;

public class CatalogLyricsTests
{
    [Fact]
    public async Task ATracksLyricsAreLookedUpByItsNames_AndAskedForOnce()
    {
        var fetcher = new StubFetcher(LyricsFetchOutcome.Answered(new LyricsResult("[00:01.00]Work it", "Work it", false)));
        var lyrics = Lyrics(fetcher);

        var first = await lyrics.ForAsync("1", default);
        var second = await lyrics.ForAsync("1", default);

        Assert.Equal(("[00:01.00]Work it", "Work it", "Lrclib"), (first!.Synced, first.Plain, first.LyricsOrigin));
        Assert.Equal(first, second);
        var asked = Assert.Single(fetcher.Asked);
        Assert.Equal(("Harder", "Daft Punk", "Discovery", 224), (asked.Title, asked.Artist, asked.Album, asked.DurationSeconds));
    }

    [Fact]
    public async Task NoLyricsAnywhere_IsAnAnswerWithoutWords()
    {
        var answer = await Lyrics(new StubFetcher(LyricsFetchOutcome.Answered(null))).ForAsync("1", default);

        Assert.Equal(new CatalogLyricsResponse(null, null, false, null, null), answer);
    }

    [Fact]
    public async Task WithEverySourceOff_NothingIsRemembered()
    {
        var fetcher = new StubFetcher(LyricsFetchOutcome.NoneEnabled);
        var lyrics = Lyrics(fetcher);

        await lyrics.ForAsync("1", default);
        await lyrics.ForAsync("1", default);

        Assert.Equal(2, fetcher.Asked.Count);
    }

    [Fact]
    public async Task ATrackDeezerDoesNotHave_IsNull() =>
        Assert.Null(await Lyrics(new StubFetcher(LyricsFetchOutcome.NoneEnabled)).ForAsync("2", default));

    private static CatalogLyrics Lyrics(ILyricsFetcher fetcher)
    {
        var deezer = new FakeDeezerCatalogService();
        deezer.TracksById["1"] = new DeezerCatalogTrack("1", "Harder", "Daft Punk", "Discovery", 2001, 4, 224_000, null);
        return new CatalogLyrics(deezer, fetcher, new MemoryCache(new MemoryCacheOptions()));
    }

    private sealed class StubFetcher(LyricsFetchOutcome outcome) : ILyricsFetcher
    {
        public List<SongMetadata> Asked { get; } = [];

        public Task<LyricsFetchOutcome> FetchAsync(SongMetadata song, bool songHasNoLyrics, CancellationToken ct = default)
        {
            Asked.Add(song);
            return Task.FromResult(outcome);
        }
    }
}
