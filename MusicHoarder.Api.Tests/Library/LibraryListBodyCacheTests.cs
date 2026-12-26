using System.IO.Compression;
using Microsoft.Net.Http.Headers;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryListBodyCacheTests
{
    private const int MB = 1024 * 1024;
    private static readonly EntityTagHeaderValue Tag = new("\"t\"", isWeak: true);

    [Fact]
    public async Task Large_lists_of_many_accounts_are_held_together()
    {
        var cache = new LibraryListBodyCache();
        var callers = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();
        var json = new byte[MB];
        foreach (var caller in callers)
            await AskAsync(cache, caller, () => BodyOf(Enumerable.Repeat(json, 40)));

        foreach (var caller in callers)
            Assert.False(await AskAsync(cache, caller, () => BodyOf([json])));
    }

    [Fact]
    public async Task The_least_recently_used_goes_when_the_bytes_held_pass_the_limit()
    {
        var cache = new LibraryListBodyCache();
        var random = new byte[40 * MB];
        new Random(1).NextBytes(random);
        var body = BodyOf([random]);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await AskAsync(cache, a, () => body);
        await AskAsync(cache, b, () => body);
        await AskAsync(cache, a, () => body);

        await AskAsync(cache, c, () => body);

        Assert.False(await AskAsync(cache, a, () => body));
        Assert.True(await AskAsync(cache, b, () => body));
    }

    [Fact]
    public async Task One_account_asking_for_ever_new_variants_keeps_only_its_last_few()
    {
        var cache = new LibraryListBodyCache();
        var body = BodyOf([[1]]);
        var (other, caller) = (Guid.NewGuid(), Guid.NewGuid());
        await AskAsync(cache, other, () => body);
        await AskAsync(cache, caller, () => body);
        for (var i = 0; i < LibraryListBodyCache.MaxVariantsPerCaller; i++)
            await AskAsync(cache, caller, () => body, $"/songs?x={i}");

        Assert.False(await AskAsync(cache, other, () => body));
        Assert.False(await AskAsync(cache, caller, () => body, "/songs?x=0"));
        Assert.True(await AskAsync(cache, caller, () => body));
    }

    [Fact]
    public async Task Two_accounts_asking_at_once_each_get_their_own()
    {
        var cache = new LibraryListBodyCache();
        var finish = new TaskCompletionSource<LibraryListBodyCache.Body?>();
        var first = cache.GetOrRenderAsync(Guid.NewGuid(), "/songs", Tag, () => finish.Task, default);
        var theirs = BodyOf([[2]]);

        Assert.Same(theirs, await cache.GetOrRenderAsync(
            Guid.NewGuid(), "/songs", Tag, () => Task.FromResult<LibraryListBodyCache.Body?>(theirs), default));

        var mine = BodyOf([[1]]);
        finish.SetResult(mine);
        Assert.Same(mine, await first);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4 * MB)]
    [InlineData(9 * MB + 123)]
    public void A_list_written_in_pieces_comes_back_whole(int length)
    {
        var json = new byte[length];
        for (var i = 0; i < length; i++)
            json[i] = (byte)(i * 31 % 251);

        var body = BodyOf(json.Chunk(15_001));

        var plain = new MemoryStream();
        using (var brotli = new BrotliStream(new MemoryStream(body.Brotli), CompressionMode.Decompress))
            brotli.CopyTo(plain);
        Assert.Equal(length, body.PlainLength);
        Assert.True(json.AsSpan().SequenceEqual(plain.ToArray()));
    }

    /// <summary>Whether the body had to be rendered.</summary>
    private static async Task<bool> AskAsync(
        LibraryListBodyCache cache, Guid caller, Func<LibraryListBodyCache.Body> render, string variant = "/songs")
    {
        var rendered = false;
        await cache.GetOrRenderAsync(caller, variant, Tag, () =>
        {
            rendered = true;
            return Task.FromResult<LibraryListBodyCache.Body?>(render());
        }, default);
        return rendered;
    }

    private static LibraryListBodyCache.Body BodyOf(IEnumerable<byte[]> pieces)
    {
        using var compressor = new LibraryListBodyCache.Compressor();
        foreach (var piece in pieces)
        {
            compressor.Write(piece);
            compressor.Flush();
        }
        return compressor.Finish("application/json");
    }
}
