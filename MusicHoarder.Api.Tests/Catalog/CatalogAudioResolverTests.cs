using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;

namespace MusicHoarder.Api.Tests.Catalog;

public class CatalogAudioResolverTests
{
    private static (CatalogAudioResolver Resolver, FakeLocator Locator) Build(
        FakeLocator? locator = null, FakeVideoStore? videos = null, bool knownTrack = true, Exception? lookupFailure = null)
    {
        var deezer = new FakeDeezerCatalogService { LookupFailure = lookupFailure };
        if (knownTrack)
            deezer.TracksById["42"] = new DeezerCatalogTrack("42", "Harder", "Daft Punk", "Discovery", 2001, 4, 224_000, "GBDUW0000059");
        locator ??= new FakeLocator(_ => CatalogTestData.Audio());
        var resolver = new CatalogAudioResolver(deezer, locator, videos ?? new FakeVideoStore(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System,
            NullLogger<CatalogAudioResolver>.Instance);
        return (resolver, locator);
    }

    private static CatalogResolveException Gone() => new(CatalogResolveFailure.VideoGone, "gone");

    [Fact]
    public async Task TheFirstPlay_SearchesForTheDeezerTrack_AndStoresTheVideoItOpened()
    {
        DeezerCatalogTrack? seen = null;
        var videos = new FakeVideoStore();
        var (resolver, _) = Build(new FakeLocator(_ => CatalogTestData.Audio(), (track, _) =>
        {
            seen = track;
            return new CatalogVideo("found", "Daft Punk - Harder", 224_000);
        }), videos);

        await resolver.ResolveAsync("42", default);

        Assert.Equal(("Daft Punk", "Harder", 224_000), (seen!.Artist, seen.Title, seen.DurationMs));
        Assert.Equal("found", videos.Videos["42"].Id);
    }

    [Fact]
    public async Task AStoredVideo_IsOpenedWithoutAskingDeezerOrSearching()
    {
        var videos = new FakeVideoStore { Videos = { ["42"] = new CatalogVideo("stored", "t", null) } };
        CatalogVideo? opened = null;
        var (resolver, locator) = Build(new FakeLocator(v => { opened = v; return CatalogTestData.Audio(); }), videos, knownTrack: false);

        await resolver.ResolveAsync("42", default);

        Assert.Equal("stored", opened!.Id);
        Assert.Equal(0, locator.Searches);
    }

    [Fact]
    public async Task AVideoThatIsGone_IsReplacedByAnotherOne()
    {
        var videos = new FakeVideoStore { Videos = { ["42"] = new CatalogVideo("stored", "t", null) } };
        var (resolver, locator) = Build(new FakeLocator(
            v => v.Id is "stored" or "blocked" ? throw Gone() : CatalogTestData.Audio(),
            (_, rejected) => new CatalogVideo(rejected.Contains("blocked") ? "third" : "blocked", "t", null)), videos);

        await resolver.ResolveAsync("42", default);

        Assert.Equal("third", videos.Videos["42"].Id);
        Assert.Equal(2, locator.Searches);
    }

    [Fact]
    public async Task ATrackWhoseEveryVideoIsGone_Fails_AndStoresNothing()
    {
        var videos = new FakeVideoStore();
        var (resolver, locator) = Build(new FakeLocator(
            _ => throw Gone(), (_, rejected) => new CatalogVideo($"v{rejected.Count}", "t", null)), videos);

        var ex = await Assert.ThrowsAsync<CatalogResolveException>(() => resolver.ResolveAsync("42", default));

        Assert.Equal(CatalogResolveFailure.VideoGone, ex.Kind);
        Assert.Equal(3, locator.Searches);
        Assert.Empty(videos.Videos);
    }

    [Fact]
    public async Task AFailureThatIsNotTheVideos_KeepsTheStoredChoice()
    {
        var videos = new FakeVideoStore { Videos = { ["42"] = new CatalogVideo("stored", "t", null) } };
        var (resolver, locator) = Build(new FakeLocator(_ => throw new CatalogResolveException(CatalogResolveFailure.YtDlpFailed, "bot check")), videos);

        await Assert.ThrowsAsync<CatalogResolveException>(() => resolver.ResolveAsync("42", default));

        Assert.Equal("stored", videos.Videos["42"].Id);
        Assert.Equal(0, locator.Searches);
    }

    [Fact]
    public async Task Warming_LeavesASlotFree_AndThePlayThatFollowsJoinsIt()
    {
        var gate = new TaskCompletionSource();
        var locator = new FakeLocator(_ => CatalogTestData.Audio()) { Gate = gate };
        var deezer = new FakeDeezerCatalogService();
        for (var id = 1; id <= 5; id++)
            deezer.TracksById[$"{id}"] = new DeezerCatalogTrack($"{id}", $"Song {id}", "Artist", "Album", 2001, 1, 200_000, null);
        var resolver = new CatalogAudioResolver(deezer, locator, new FakeVideoStore(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System,
            NullLogger<CatalogAudioResolver>.Instance);

        for (var id = 1; id <= 5; id++)
            Assert.Equal(id < CatalogAudioResolver.YtDlpSlots, resolver.Warm($"{id}"));
        Assert.Equal(CatalogAudioResolver.YtDlpSlots - 1, locator.Calls);

        var play = resolver.ResolveAsync("1", default);
        gate.SetResult();
        await play;
        Assert.Equal(CatalogAudioResolver.YtDlpSlots - 1, locator.Calls);
    }

    [Fact]
    public async Task GuessesMadeAtTheSameMoment_StillLeaveASlotFree()
    {
        for (var round = 0; round < 50; round++)
        {
            var gate = new TaskCompletionSource();
            var locator = new FakeLocator(_ => CatalogTestData.Audio()) { Gate = gate };
            var deezer = new FakeDeezerCatalogService();
            for (var id = 1; id <= 9; id++)
                deezer.TracksById[$"{id}"] = new DeezerCatalogTrack($"{id}", $"Song {id}", "Artist", "Album", 2001, 1, 200_000, null);
            var resolver = new CatalogAudioResolver(deezer, locator, new FakeVideoStore(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System,
                NullLogger<CatalogAudioResolver>.Instance);

            using var together = new Barrier(8);
            var started = await Task.WhenAll(Enumerable.Range(1, 8).Select(id => Task.Factory.StartNew(() =>
            {
                together.SignalAndWait();
                return resolver.Warm($"{id}");
            }, TaskCreationOptions.LongRunning)));

            Assert.InRange(started.Count(s => s), 1, CatalogAudioResolver.YtDlpSlots - 1);
            var before = locator.Calls;
            var play = resolver.ResolveAsync("9", default);
            Assert.Equal(before + 1, locator.Calls);
            gate.SetResult();
            await play;
        }
    }

    [Fact]
    public async Task SongsSkippedWhileTheyWaitTheirTurn_AreNeverLookedUp()
    {
        var gate = new TaskCompletionSource();
        var locator = new FakeLocator(_ => CatalogTestData.Audio()) { Gate = gate };
        var deezer = new FakeDeezerCatalogService();
        for (var id = 1; id <= 20; id++)
            deezer.TracksById[$"{id}"] = new DeezerCatalogTrack($"{id}", $"Song {id}", "Artist", "Album", 2001, 1, 200_000, null);
        var resolver = new CatalogAudioResolver(deezer, locator, new FakeVideoStore(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System,
            NullLogger<CatalogAudioResolver>.Instance);

        using var skipping = new CancellationTokenSource();
        var skipped = Enumerable.Range(1, 19).Select(id => resolver.ResolveAsync($"{id}", skipping.Token)).ToArray();
        var wanted = resolver.ResolveAsync("20", default);
        // A song two people wait for stays while one of them does.
        var shared = resolver.ResolveAsync("19", default);
        await skipping.CancelAsync();
        foreach (var task in skipped)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        gate.SetResult();
        await wanted;
        await shared;

        // The ones already at work, and the two still wanted.
        Assert.Equal(CatalogAudioResolver.YtDlpSlots + 2, locator.Calls);
        // One that was dropped can be asked for again.
        await resolver.ResolveAsync("10", default);
    }

    [Fact]
    public async Task AResolvedStream_IsReusedWhileItsUrlLives()
    {
        var (resolver, locator) = Build();

        var first = await resolver.ResolveAsync("42", default);
        var second = await resolver.ResolveAsync("42", default);

        Assert.Same(first, second);
        Assert.Equal(1, locator.Calls);
    }

    [Fact]
    public async Task AUrlAboutToLapse_IsNotKept()
    {
        var soon = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds();
        var (resolver, locator) = Build(new FakeLocator(_ => CatalogTestData.Audio(expire: soon)));

        await resolver.ResolveAsync("42", default);
        await resolver.ResolveAsync("42", default);

        Assert.Equal(2, locator.Calls);
    }

    [Fact]
    public async Task InvalidatingAnId_MakesTheNextCallResolveAgain()
    {
        var (resolver, locator) = Build();

        var stale = await resolver.ResolveAsync("42", default);
        resolver.Invalidate("42", stale.StreamUrl);
        await resolver.ResolveAsync("42", default);

        Assert.Equal(2, locator.Calls);
    }

    [Fact]
    public async Task InvalidatingAnOlderUrl_KeepsTheNewerStream()
    {
        var (resolver, locator) = Build();

        await resolver.ResolveAsync("42", default);
        resolver.Invalidate("42", "https://rr9.googlevideo.com/videoplayback?id=old");
        await resolver.ResolveAsync("42", default);

        Assert.Equal(1, locator.Calls);
    }

    [Theory]
    [InlineData("rate-limited")]
    [InlineData("unreachable")]
    [InlineData("timed-out")]
    public async Task DeezerFailingTheLookup_IsReportedAsCatalogUnavailable(string how)
    {
        Exception failure = how switch
        {
            "rate-limited" => new ProviderRateLimitedException(TimeSpan.FromSeconds(5)),
            "timed-out" => new TaskCanceledException("HttpClient.Timeout elapsed", new TimeoutException()),
            _ => new HttpRequestException("connection refused"),
        };
        var (resolver, locator) = Build(lookupFailure: failure);

        var ex = await Assert.ThrowsAsync<CatalogResolveException>(() => resolver.ResolveAsync("42", default));

        Assert.Equal(CatalogResolveFailure.CatalogUnavailable, ex.Kind);
        Assert.Equal(0, locator.Calls);
        var result = Assert.IsAssignableFrom<IStatusCodeHttpResult>(CatalogEndpoints.ResolveFailure(ex, showHostDetails: true));
        Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
    }

    [Fact]
    public async Task YtDlpRunsAreCapped()
    {
        var gate = new TaskCompletionSource();
        var running = 0;
        var locator = new FakeLocator(_ =>
        {
            Interlocked.Increment(ref running);
            gate.Task.Wait();
            Interlocked.Decrement(ref running);
            return CatalogTestData.Audio();
        });
        var deezer = new FakeDeezerCatalogService();
        string[] ids = ["1", "2", "3", "4", "5"];
        foreach (var id in ids)
            deezer.TracksById[id] = new DeezerCatalogTrack(id, "Song " + id, "Artist", "Album", 2001, 1, 200_000, null);
        var resolver = new CatalogAudioResolver(deezer, locator, new FakeVideoStore(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System,
            NullLogger<CatalogAudioResolver>.Instance);

        var calls = ids.Select(id => Task.Run(() => resolver.ResolveAsync(id, default))).ToList();
        // Wait for the runs rather than a fixed time: under a busy thread pool the calls can take
        // longer than any fixed delay just to start. Then give another the chance to slip in.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref running) < CatalogAudioResolver.YtDlpSlots && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await Task.Delay(300);
        // Every run that started is still waiting on the gate, so this is how many went at once.
        var peakWhileBlocked = Volatile.Read(ref running);
        gate.SetResult();
        await Task.WhenAll(calls);

        Assert.Equal(CatalogAudioResolver.YtDlpSlots, peakWhileBlocked);
        Assert.Equal(ids.Length, locator.Calls);
    }

    [Fact]
    public async Task ConcurrentCallsForOneId_ShareASingleResolve()
    {
        var gate = new TaskCompletionSource();
        var (resolver, locator) = Build(new FakeLocator(_ => CatalogTestData.Audio()) { Gate = gate });

        var calls = Enumerable.Range(0, 5).Select(_ => resolver.ResolveAsync("42", default)).ToList();
        gate.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, locator.Calls);
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public async Task ACallerThatCancels_DoesNotCancelTheSharedResolve()
    {
        var gate = new TaskCompletionSource();
        var (resolver, locator) = Build(new FakeLocator(_ => CatalogTestData.Audio()) { Gate = gate });
        using var cts = new CancellationTokenSource();

        var leaving = resolver.ResolveAsync("42", cts.Token);
        var staying = resolver.ResolveAsync("42", default);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        gate.SetResult();

        Assert.Equal("vid123", (await staying).YouTubeVideoId);
        Assert.Equal(1, locator.Calls);
    }

    [Fact]
    public async Task AFailedResolve_IsNotCached_AndTheNextCallTriesAgain()
    {
        var attempt = 0;
        var (resolver, locator) = Build(new FakeLocator(_ =>
            ++attempt == 1
                ? throw new CatalogResolveException(CatalogResolveFailure.YtDlpFailed, "boom")
                : CatalogTestData.Audio()));

        await Assert.ThrowsAsync<CatalogResolveException>(() => resolver.ResolveAsync("42", default));
        var audio = await resolver.ResolveAsync("42", default);

        Assert.Equal("vid123", audio.YouTubeVideoId);
        Assert.Equal(2, locator.Calls);
    }

    [Fact]
    public async Task ATrackDeezerDoesNotKnow_IsNotFound_WithoutAskingYouTube()
    {
        var (resolver, locator) = Build(knownTrack: false);

        var ex = await Assert.ThrowsAsync<CatalogResolveException>(() => resolver.ResolveAsync("42", default));

        Assert.Equal(CatalogResolveFailure.NotFound, ex.Kind);
        Assert.Equal(0, locator.Calls);
    }

    [Theory]
    [InlineData(CatalogResolveFailure.NotFound, 404, "not_found")]
    [InlineData(CatalogResolveFailure.YtDlpFailed, 422, "youtube_failed")]
    [InlineData(CatalogResolveFailure.YtDlpMissing, 503, "youtube_unavailable")]
    public async Task TheResolveEndpoint_MapsEachFailureToItsStatusAndErrorCode(CatalogResolveFailure kind, int status, string error)
    {
        var (resolver, _) = Build(new FakeLocator(_ => throw new CatalogResolveException(kind, "the message")));

        var result = await CatalogEndpoints.ResolveFull("42", resolver, default);

        Assert.Equal(status, ((IStatusCodeHttpResult)result).StatusCode);
        var value = ((IValueHttpResult)result).Value!;
        Assert.Equal(error, value.GetType().GetProperty("error")!.GetValue(value));
        Assert.Equal("the message", value.GetType().GetProperty("message")!.GetValue(value));
    }

    [Fact]
    public async Task WhatYtDlpWrote_IsNotShownToAMember()
    {
        var (resolver, _) = Build(new FakeLocator(_ => throw new CatalogResolveException(CatalogResolveFailure.YtDlpFailed, "exited 1: /data/cookies")));
        var member = new TestCurrentUserAccessor(new CurrentUser(TestUsers.FriendId, "m@test.local", UserRole.Member, "M"));

        var result = await CatalogEndpoints.ResolveFull("42", resolver, default, currentUser: member);

        var value = ((IValueHttpResult)result).Value!;
        Assert.DoesNotContain("cookies", (string)value.GetType().GetProperty("message")!.GetValue(value)!);
    }

    [Fact]
    public async Task TheResolveEndpoint_Answers400_ForANonNumericId()
    {
        var (resolver, locator) = Build();

        var result = await CatalogEndpoints.ResolveFull("x1", resolver, default);

        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(0, locator.Calls);
    }
}
