using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

public static class UserRowLock
{
    /// <summary>
    /// Runs <paramref name="work"/> in a transaction that holds one account's row lock, so two changes to how
    /// that account signs in cannot each pass a check the other is about to undo, and no password sign-in
    /// (which writes the same row) lands between reading the account's sessions and saving a new password.
    /// The work is run again if the connection drops, so it must read everything it uses itself. Without a
    /// relational database (the in-memory test provider) it simply runs.
    /// </summary>
    public static async Task<T> WithUserLockedAsync<T>(
        this MusicHoarderDbContext db, Guid userId, Func<Task<T>> work, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        if (!db.Database.IsRelational())
            return await work();

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM \"Users\" WHERE \"Id\" = {userId} FOR UPDATE", ct);
            var result = await work();
            await tx.CommitAsync(ct);
            return result;
        });
    }
}
