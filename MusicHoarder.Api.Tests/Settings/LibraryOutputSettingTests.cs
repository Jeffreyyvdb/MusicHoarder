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
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Library;

namespace MusicHoarder.Api.Tests.Settings;

public class LibraryOutputSettingTests
{
    private const string TitleOnly = "{albumartist}/{album}/{title}";

    [Fact]
    public async Task AChosenTemplate_IsSaved_AndABrokenOneIsRefused()
    {
        await using var app = await StartAsync("Folders");
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(LibraryPathTemplate.Default.Source, await TemplateAsync(http));

        using var saved = await http.PutAsJsonAsync("/api/settings", new { libraryOutput = new { pathTemplate = TitleOnly } });
        using var refused = await http.PutAsJsonAsync("/api/settings", new { libraryOutput = new { pathTemplate = "{title}" } });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(TitleOnly, await TemplateAsync(http));
    }

    [Fact]
    public async Task Example_ShowsWhatATemplateDoes_OrWhyItCannotBeUsed()
    {
        await using var app = await StartAsync("Folders");
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var good = await PostAsync<LibraryPathExample>(http, "example", TitleOnly);
        var bad = await PostAsync<LibraryPathExample>(http, "example", "{albumartist}/{album}/{name}");

        Assert.Null(good.Error);
        Assert.Equal(
            [
                "Mara Vale/Demos/Paper Boats.flac",
                "The Lanterns/Live at Home/Daylight.flac",
                "The Lanterns/Night Signals/04 - Interlude.flac",
                "The Lanterns/Night Signals/Interlude.flac",
                "The Lanterns/Night Signals/Night Drive.flac",
            ],
            good.Paths);
        Assert.Contains("{name} is not known", bad.Error);
        Assert.Empty(bad.Paths);
    }

    [Fact]
    public async Task Changes_CountsTheFilesThatWouldMove_AndMovesNothing()
    {
        await using var app = await StartAsync("Folders");
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var song = LibraryBuilderServiceTests.CreateMatchedSong("/source/a.mp3", 1, "Song");
            song.MarkBuildDone("/dest/Artist/2026 - Album/01 - Song.mp3");
            db.Songs.Add(song);
            await db.SaveChangesAsync();
        }
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var changes = await PostAsync<LibraryMovePreview>(http, "changes", TitleOnly);
        using var refused = await http.PostAsJsonAsync("/api/settings/library-path/changes", new { pathTemplate = "{title}" });

        Assert.Equal((1, 0), (changes.Files, changes.Separated));
        Assert.Equal([new LibraryMoveExample("Artist/2026 - Album/01 - Song.mp3", "Artist/Album/Song.mp3")], changes.Examples);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task HostedStorage_OffersNoTemplate()
    {
        await using var app = await StartAsync("Hosted");
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Null(await TemplateAsync(http));
    }

    [Fact]
    public async Task ADemoVisitor_DoesNotSeeTheTemplate()
    {
        await using var app = await StartAsync("Folders", TestCurrentUserAccessor.DemoUser);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Null(await TemplateAsync(http));
    }

    private static async Task<T> PostAsync<T>(HttpClient http, string what, string pathTemplate)
    {
        using var response = await http.PostAsJsonAsync($"/api/settings/library-path/{what}", new { pathTemplate });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<string?> TemplateAsync(HttpClient http)
    {
        var output = (await http.GetFromJsonAsync<JsonElement>("/api/settings")).GetProperty("libraryOutput");
        return output.ValueKind == JsonValueKind.Null ? null : output.GetProperty("pathTemplate").GetString();
    }

    private static async Task<WebApplication> StartAsync(string storageMode, CurrentUser? user = null)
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
        builder.Services.AddScoped<ICurrentUserAccessor>(_ => new TestCurrentUserAccessor(user ?? TestCurrentUserAccessor.OwnerUser));
        var app = builder.Build();
        app.MapSettingsEndpoints();
        await app.StartAsync();
        return app;
    }
}
