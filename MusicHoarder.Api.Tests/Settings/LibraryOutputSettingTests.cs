using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Settings;

public class LibraryOutputSettingTests
{
    [Fact]
    public async Task AChosenFormat_IsSaved_AndAnUnknownOneIsRefused()
    {
        await using var app = await StartAsync("Folders");
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal("Numbered", await FormatAsync(http));

        using var saved = await http.PutAsJsonAsync("/api/settings", new { libraryOutput = new { trackFileNameFormat = "TitleOnly" } });
        using var refused = await http.PutAsJsonAsync("/api/settings", new { libraryOutput = new { trackFileNameFormat = "1" } });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("TitleOnly", await FormatAsync(http));
    }

    [Fact]
    public async Task HostedStorage_OffersNoFormat()
    {
        await using var app = await StartAsync("Hosted");
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Null(await FormatAsync(http));
    }

    private static async Task<string?> FormatAsync(HttpClient http)
    {
        var output = (await http.GetFromJsonAsync<JsonElement>("/api/settings")).GetProperty("libraryOutput");
        return output.ValueKind == JsonValueKind.Null ? null : output.GetProperty("trackFileNameFormat").GetString();
    }

    private static async Task<WebApplication> StartAsync(string storageMode)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/source",
            ["MusicEnricher:DestinationDirectory"] = "/dest",
            ["MusicEnricher:DownloadDirectory"] = "/downloads",
            ["MusicEnricher:StorageMode"] = storageMode,
            ["Auth:OwnerEmail"] = TestCurrentUserAccessor.OwnerUser.Email,
        });
        builder.Services.AddMusicHoarderServices();
        builder.Services.RemoveAll<IHostedService>();
        var database = "library-output-" + Guid.NewGuid();
        builder.Services.AddDbContext<MusicHoarderDbContext>(options => options.UseInMemoryDatabase(database));
        builder.Services.AddScoped<ICurrentUserAccessor>(_ => new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser));
        var app = builder.Build();
        app.MapSettingsEndpoints();
        await app.StartAsync();
        return app;
    }
}
