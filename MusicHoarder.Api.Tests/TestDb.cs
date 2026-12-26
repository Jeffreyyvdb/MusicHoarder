global using static MusicHoarder.Api.Tests.TestDb;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests;

internal static class TestDb
{
    /// <summary>A context on an in-memory store of its own; contexts given the same <paramref name="name"/> share one.</summary>
    public static MusicHoarderDbContext NewContext(string? name = null) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString("N"))
            .Options);

    /// <summary>Opens contexts on the store <paramref name="db"/> reads, filtered to the same user.</summary>
    public static IDbContextFactory<MusicHoarderDbContext> SameStoreFactory(this MusicHoarderDbContext db) => new StoreFactory(db);

    private sealed class StoreFactory(MusicHoarderDbContext db) : IDbContextFactory<MusicHoarderDbContext>
    {
        private readonly DbContextOptions _options = (DbContextOptions)db.GetService<IDbContextOptions>();
        private readonly Guid? _userId = db.CurrentFilterUserId;

        public MusicHoarderDbContext CreateDbContext() => _userId is { } id
            ? new(_options, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser with { Id = id }))
            : new(_options);
    }
}
