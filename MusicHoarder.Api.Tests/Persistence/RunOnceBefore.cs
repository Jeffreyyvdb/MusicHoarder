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
