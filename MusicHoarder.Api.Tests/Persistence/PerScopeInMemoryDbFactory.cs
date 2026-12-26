using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

internal sealed class PerScopeInMemoryDbFactory(string dbName) : IServiceScopeFactory
{
    public MusicHoarderDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options);

    public IServiceScope CreateScope() => new Scope(CreateDb());

    private sealed class Scope(MusicHoarderDbContext db) : IServiceScope, IServiceProvider
    {
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
        public void Dispose() => db.Dispose();
    }
}
