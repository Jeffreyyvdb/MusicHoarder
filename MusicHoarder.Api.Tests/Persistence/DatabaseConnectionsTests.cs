using MusicHoarder.Api.Persistence;
using Npgsql;

namespace MusicHoarder.Api.Tests.Persistence;

public class DatabaseConnectionsTests
{
    [Theory]
    [InlineData("Host=db;Database=music", 16, 100)]
    [InlineData("Host=db;Database=music;Minimum Pool Size=3;Max Auto Prepare=7", 3, 7)]
    [InlineData("Host=db;Database=music;Minimum Pool Size=0;Max Auto Prepare=0", 0, 0)]
    [InlineData("Host=db;Database=music;Maximum Pool Size=5", 5, 100)]
    [InlineData("Host=db;Database=music;Pooling=false", 0, 0)]
    public void Tuned_KeepsConnectionsAndStatements_UnlessTheConnectionStringDecides(string given, int open, int prepared)
    {
        var tuned = new NpgsqlConnectionStringBuilder(DatabaseConnections.Tuned(given));
        Assert.Equal((open, prepared), (tuned.MinPoolSize, tuned.MaxAutoPrepare));
    }

    [Fact]
    public void Tuned_ChangesNothingElse()
    {
        var given = new NpgsqlConnectionStringBuilder("Host=db;Port=5433;Username=me;Password=p-w;Database=music");
        var tuned = new NpgsqlConnectionStringBuilder(DatabaseConnections.Tuned(given.ConnectionString));
        tuned.Remove("Minimum Pool Size");
        tuned.Remove("Max Auto Prepare");
        Assert.Equal(given.ConnectionString, tuned.ConnectionString);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Tuned_LeavesAMissingConnectionStringAlone(string? given) => Assert.Equal(given, DatabaseConnections.Tuned(given));
}
