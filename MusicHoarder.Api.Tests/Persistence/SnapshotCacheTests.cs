using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Persistence;

public class SnapshotCacheTests
{
    private static readonly Guid Caller = TestUsers.OwnerId;

    [PostgresFact]
    public async Task ReadAsync_ReadsAgain_AfterAnyCommittedWrite_AndNotBefore()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        await using var writer = database.NewContext();
        await Execute(writer, "CREATE TABLE answers (n int)");
        await Execute(writer, "INSERT INTO answers VALUES (1)");
        var cache = new SnapshotCache();
        var reads = 0;
        Task<string> Read() => SnapshotCache.ReadAsync(cache, db, Caller, "answers", async () =>
        {
            reads++;
            return (await db.Database.SqlQueryRaw<int>("SELECT n AS \"Value\" FROM answers").SingleAsync()).ToString();
        });

        // Transaction ids are the server's, not the database's, so a test writing next to this one
        // moves the snapshot as well. A repeat between two of its writes is answered without reading.
        var kept = false;
        for (var attempt = 0; attempt < 500 && !kept; attempt++)
        {
            Assert.Equal("1", await Read());
            var before = reads;
            Assert.Equal("1", await Read());
            kept = reads == before;
        }
        Assert.True(kept);

        await using (var open = await writer.Database.BeginTransactionAsync())
        {
            await Execute(writer, "UPDATE answers SET n = 2");
            Assert.Equal("1", await Read());
            await open.CommitAsync();
        }
        Assert.Equal("2", await Read());
        Assert.Equal("2", await Read());

        // The write lands while the answer is being read: that answer is not kept.
        var raced = await SnapshotCache.ReadAsync(cache, db, Caller, "raced", async () =>
        {
            var value = (await db.Database.SqlQueryRaw<int>("SELECT n AS \"Value\" FROM answers").SingleAsync()).ToString();
            await Execute(writer, "UPDATE answers SET n = 3");
            return value;
        });
        Assert.Equal("2", raced);
        Assert.Equal("3", await SnapshotCache.ReadAsync(cache, db, Caller, "raced", async () =>
            (await db.Database.SqlQueryRaw<int>("SELECT n AS \"Value\" FROM answers").SingleAsync()).ToString()));
    }

    [PostgresFact]
    public async Task ReadAsync_NeverHandsOneAccountsAnswerToAnother()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var cache = new SnapshotCache();

        Assert.Equal("owner", await SnapshotCache.ReadAsync(cache, db, Caller, "name", () => Task.FromResult("owner")));
        Assert.Equal("friend", await SnapshotCache.ReadAsync(cache, db, TestUsers.FriendId, "name", () => Task.FromResult("friend")));
        Assert.Equal("nobody", await SnapshotCache.ReadAsync(cache, db, Guid.Empty, "name", () => Task.FromResult("nobody")));
        Assert.Equal("somebody", await SnapshotCache.ReadAsync(cache, db, Guid.Empty, "name", () => Task.FromResult("somebody")));
    }

    [PostgresFact]
    public async Task ReadAsync_ReadsAgain_WhenTheAnswerWasNotToBeKept()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var cache = new SnapshotCache();

        for (var read = 1; read <= 3; read++)
            Assert.Equal($"{read}", await SnapshotCache.ReadAsync(
                cache, db, Caller, "partial", () => Task.FromResult($"{read}"), keep: () => false));
    }

    private static Task Execute(MusicHoarderDbContext db, string sql) => db.Database.ExecuteSqlRawAsync(sql);
}
