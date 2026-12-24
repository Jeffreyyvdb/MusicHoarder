using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Tests.RateLimiting;

public class ReconfigurableRateLimiterTests
{
    [Fact]
    public async Task AcquireAsync_IsSafeUnderConcurrentReconfiguration()
    {
        var limiter = new ReconfigurableRateLimiter();

        // Hammer the (re)build path from many threads with alternating rates: the lock must keep the
        // shared limiter field consistent and never throw.
        var tasks = Enumerable.Range(0, 50).Select(async i =>
        {
            using var lease = await limiter.AcquireAsync(requestsPerSecond: 20 + (i % 3));
            return lease.IsAcquired;
        });

        var results = await Task.WhenAll(tasks);
        Assert.Contains(true, results);
    }
}
