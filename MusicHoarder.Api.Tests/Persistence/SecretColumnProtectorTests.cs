using System.Linq.Expressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// The EF InMemory provider keeps model values, not converted ones, so these tests cannot read
/// "what the database holds". They pin the parts that decide it instead: the protector, the
/// converter EF is given for each column, and which rows the startup step rewrites.
/// </summary>
public class SecretColumnProtectorTests
{
    [Fact]
    public void A_value_written_before_encryption_reads_unchanged()
    {
        Assert.Equal("plain-token", NewProtector().Unprotect("plain-token"));
    }

    [Fact]
    public void A_value_from_another_key_ring_reads_as_null()
    {
        // What a lost keys directory looks like: the row reads as not connected rather than throwing.
        var stored = NewProtector().Protect("refresh-token");

        Assert.Null(NewProtector().Unprotect(stored));
    }

    [Fact]
    public void Contexts_with_different_protectors_never_share_a_cached_model()
    {
        // The protector lives in the model as a converter; a shared model would decrypt with the
        // wrong keys.
        var options = NewOptions();
        var first = NewProtector();
        var second = NewProtector();
        using var a = new MusicHoarderDbContext(options, new NoUser(), first);
        using var b = new MusicHoarderDbContext(options, new NoUser(), second);

        var fromA = a.Model.FindEntityType(typeof(SpotifySettings))!.FindProperty(nameof(SpotifySettings.RefreshToken))!.GetValueConverter()!;
        var fromB = b.Model.FindEntityType(typeof(SpotifySettings))!.FindProperty(nameof(SpotifySettings.RefreshToken))!.GetValueConverter()!;

        Assert.Equal("v", first.Unprotect((string)fromA.ConvertToProvider("v")!));
        Assert.Equal("v", second.Unprotect((string)fromB.ConvertToProvider("v")!));
    }

    [PostgresFact]
    public async Task Startup_rewrites_only_rows_that_still_hold_plain_text()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var protector = NewProtector();
        await using (var plain = database.NewContext())
        {
            plain.SpotifySettings.AddRange(
                new SpotifySettings { OwnerUserId = Guid.NewGuid(), RefreshToken = "legacy-refresh" },
                new SpotifySettings { OwnerUserId = Guid.NewGuid(), ClientSecret = "legacy-secret" },
                new SpotifySettings
                {
                    OwnerUserId = Guid.NewGuid(),
                    ClientSecret = protector.Protect("s"),
                    AccessToken = protector.Protect("a"),
                    RefreshToken = protector.Protect("r"),
                },
                new SpotifySettings { OwnerUserId = Guid.NewGuid() });
            await plain.SaveChangesAsync();
        }

        var protectedRow = await ReadStoredAsync(database, s => s.AccessToken != null && s.RefreshToken != null);

        Assert.Equal(2, await LegacySecretColumns.ProtectAsync(database.ContextOptions, new NoUser(), protector));

        var refreshOnly = await ReadStoredAsync(database, s => s.RefreshToken != null && s.AccessToken == null);
        var clientOnly = await ReadStoredAsync(database, s => s.ClientSecret != null && s.AccessToken == null && s.RefreshToken == null);
        Assert.StartsWith(SecretColumnProtector.Prefix, refreshOnly.RefreshToken);
        Assert.Equal("legacy-refresh", protector.Unprotect(refreshOnly.RefreshToken!));
        Assert.StartsWith(SecretColumnProtector.Prefix, clientOnly.ClientSecret);
        Assert.Equal("legacy-secret", protector.Unprotect(clientOnly.ClientSecret!));
        var after = await ReadStoredAsync(database, s => s.Id == protectedRow.Id);
        Assert.Equal(
            (protectedRow.ClientSecret, protectedRow.AccessToken, protectedRow.RefreshToken),
            (after.ClientSecret, after.AccessToken, after.RefreshToken));
    }

    /// <summary>A row as stored: a context without the protector reads the column text unchanged.</summary>
    private static async Task<SpotifySettings> ReadStoredAsync(
        PostgresTestDatabase database, Expression<Func<SpotifySettings, bool>> row)
    {
        await using var db = database.NewContext();
        return await db.SpotifySettings.IgnoreQueryFilters().AsNoTracking().SingleAsync(row);
    }

    private static SecretColumnProtector NewProtector() => new(new EphemeralDataProtectionProvider());

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private sealed class NoUser : ICurrentUserAccessor
    {
        public CurrentUser? User => null;
        public Guid UserId => Guid.Empty;
    }
}
