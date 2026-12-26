using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>Counts the calls to <c>SaveChangesAsync</c>.</summary>
internal sealed class SaveChangesCountingInterceptor : SaveChangesInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Reset() => Interlocked.Exchange(ref _count, 0);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
