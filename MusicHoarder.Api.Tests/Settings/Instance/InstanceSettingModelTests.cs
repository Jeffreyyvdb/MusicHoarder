using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Settings.Instance;

public class InstanceSettingModelTests
{
    [Fact]
    public void Only_the_secret_column_is_encrypted_and_the_table_has_no_query_filter()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        using var db = new MusicHoarderDbContext(
            options, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            new SecretColumnProtector(new EphemeralDataProtectionProvider()));

        var entity = db.Model.FindEntityType(typeof(InstanceSetting))!;

        Assert.IsType<ProtectedStringConverter>(entity.FindProperty(nameof(InstanceSetting.SecretValue))!.GetValueConverter());
        Assert.Null(entity.FindProperty(nameof(InstanceSetting.Value))!.GetValueConverter());
        Assert.Null(entity.GetDeclaredQueryFilters().FirstOrDefault());
        Assert.Equal(128, entity.FindProperty(nameof(InstanceSetting.Key))!.GetMaxLength());
    }
}
