using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>Runs <paramref name="act"/> once, just before the first command that contains <paramref name="sql"/>.</summary>
internal sealed class RunOnceBefore(string sql, Func<Task> act) : DbCommandInterceptor
{
    private bool _ran;

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    {
        if (!_ran && command.CommandText.Contains(sql, StringComparison.Ordinal))
        {
            _ran = true;
            await act();
        }
        return result;
    }
}

/// <summary>Runs <paramref name="act"/> once, just before the first save.</summary>
internal sealed class RunOnceBeforeSave(Func<Task> act) : SaveChangesInterceptor
{
    private bool _ran;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!_ran)
        {
            _ran = true;
            await act();
        }
        return result;
    }
}

/// <summary>Runs <paramref name="act"/> once, just after the first query whose SQL satisfies <paramref name="match"/>.</summary>
internal sealed class RunOnceAfter(Func<string, bool> match, Func<CancellationToken, Task> act) : DbCommandInterceptor
{
    public bool Fired { get; private set; }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
    {
        if (!Fired && match(command.CommandText))
        {
            Fired = true;
            await act(ct);
        }
        return result;
    }
}

/// <summary>Holds each save until <paramref name="participants"/> of them have arrived, so they race.</summary>
internal sealed class BarrierBeforeSave(int participants) : SaveChangesInterceptor
{
    private int _arrived;
    private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _arrived) >= participants)
            _allArrived.TrySetResult();
        else
            await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return result;
    }
}
