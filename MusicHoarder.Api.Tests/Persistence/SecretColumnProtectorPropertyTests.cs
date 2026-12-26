using CsCheck;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Persistence;

public class SecretColumnProtectorPropertyTests
{
    private static readonly string[] SecretColumns =
        [nameof(SpotifySettings.ClientSecret), nameof(SpotifySettings.AccessToken), nameof(SpotifySettings.RefreshToken)];

    [Fact]
    [Trait("Regression", "ec537ca7")]
    public void A_stored_spotify_credential_is_never_its_plain_text_and_always_reads_back()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            new TestCurrentUserAccessor(),
            new SecretColumnProtector(new EphemeralDataProtectionProvider()));
        var entity = db.Model.FindEntityType(typeof(SpotifySettings))!;

        Gen.Select(Gen.OneOf(SecretColumns), Gen.String[Gen.Char[' ', '~'], 1, 60])
            .Sample((column, secret) =>
            {
                var converter = entity.FindProperty(column)!.GetValueConverter();
                Assert.NotNull(converter);
                var stored = (string)converter.ConvertToProvider(secret)!;

                Assert.NotEqual(secret, stored);
                Assert.StartsWith(SecretColumnProtector.Prefix, stored);
                Assert.Equal(secret, converter.ConvertFromProvider(stored));
            });
    }
}
