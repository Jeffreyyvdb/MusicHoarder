global using static MusicHoarder.Api.Tests.TestDb;

using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests;

internal static class TestDb
{
    /// <summary>A context on an in-memory store of its own; contexts given the same <paramref name="name"/> share one.</summary>
    public static MusicHoarderDbContext NewContext(string? name = null) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString("N"))
            .Options);
}
