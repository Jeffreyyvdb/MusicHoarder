using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings.Instance;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Settings.Instance;

/// <summary>
/// Runs the route's real request delegate (filters, binding, serialization) over the real store, with
/// no HTTP server: what an admin's browser would get back, as text.
/// </summary>
public class InstanceSettingsEndpointsTests : IAsyncLifetime
{
    private const string Sentinel = "sentinel-5b21e0-never-return-me";

    private WebApplication _app = null!;

    public async Task InitializeAsync() => await StartAsync(new Dictionary<string, string?>(), []);

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task StartAsync(Dictionary<string, string?> environment, List<InstanceSetting> rows)
    {
        if (_app is not null)
            await _app.DisposeAsync();

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/s",
            ["MusicEnricher:DestinationDirectory"] = "/d",
        });
        builder.Configuration.AddInMemoryCollection(environment);
        builder.Configuration.AddInstanceSettings();
        builder.Services.AddLogging();
        builder.Services.AddRouting();
        builder.Services.AddSingleton<IServer, NoServer>();
        var database = Guid.NewGuid().ToString("N");
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddMusicHoarderOptions();
        builder.Services.AddInstanceSettingsServices();
        _app = builder.Build();
        _app.MapInstanceSettingsEndpoints();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.InstanceSettings.AddRange(rows);
            await db.SaveChangesAsync();
        }

        await _app.Services.GetRequiredService<InstanceSettingsStore>().LoadAsync();
    }

    private async Task<(int Status, string Body)> Call(CurrentUser? caller, string method, string? json = null)
    {
        var endpoint = ((IEndpointRouteBuilder)_app).DataSources
            .SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText!.TrimEnd('/') == "/api/settings/instance"
                && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));

        var http = new DefaultHttpContext { RequestServices = new WithCaller(_app.Services, new TestCurrentUserAccessor(caller)) };
        http.Request.Method = method;
        http.Response.Body = new MemoryStream();
        if (json is not null)
        {
            http.Request.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(json);
            http.Request.Body = new MemoryStream(bytes);
            http.Request.ContentLength = bytes.Length;
            http.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
        }

        http.SetEndpoint(endpoint);
        await endpoint.RequestDelegate!(http);
        return (http.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()));
    }

    private static JsonElement Setting(string body, string key) =>
        JsonDocument.Parse(body).RootElement.GetProperty("settings").EnumerateArray()
            .Single(s => s.GetProperty("key").GetString() == key);

    [Fact]
    public async Task An_admin_reads_every_catalog_setting_with_its_default_and_source()
    {
        var (status, body) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");

        Assert.Equal(200, status);
        var settings = JsonDocument.Parse(body).RootElement.GetProperty("settings");
        Assert.Equal(InstanceSettingsCatalog.All.Select(d => d.Key), settings.EnumerateArray().Select(s => s.GetProperty("key").GetString()));

        var model = Setting(body, "QualityGrading:Model");
        Assert.Equal("ai-grading", model.GetProperty("group").GetString());
        Assert.Equal("text", model.GetProperty("kind").GetString());
        Assert.Equal("default", model.GetProperty("source").GetString());
        Assert.Equal("deepseek/deepseek-v4-flash", model.GetProperty("value").GetString());
        Assert.Equal("deepseek/deepseek-v4-flash", model.GetProperty("defaultValue").GetString());
        Assert.True(model.GetProperty("hasValue").GetBoolean());
        Assert.False(model.GetProperty("hasSavedValue").GetBoolean());
        Assert.Equal(JsonValueKind.Null, model.GetProperty("pinnedBy").ValueKind);
    }

    [Fact]
    public async Task A_pinned_setting_names_its_variable_and_still_reports_a_hidden_saved_value()
    {
        await StartAsync(
            new Dictionary<string, string?> { ["QualityGrading:Model"] = "from/the-environment" },
            [new InstanceSetting { Key = "QualityGrading:Model", Value = "hidden/saved" }]);

        var (_, body) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");

        var model = Setting(body, "QualityGrading:Model");
        Assert.Equal("environment", model.GetProperty("source").GetString());
        Assert.Equal("from/the-environment", model.GetProperty("value").GetString());
        Assert.True(model.GetProperty("hasSavedValue").GetBoolean());
        var pin = model.GetProperty("pinnedBy");
        Assert.Equal("QUALITY_GRADING_MODEL", pin.GetProperty("variable").GetString());
        Assert.Equal("QualityGrading__Model", pin.GetProperty("configVariable").GetString());
    }

    [Fact]
    public async Task A_secret_value_is_never_in_a_response_whether_saved_through_the_app_or_set_in_the_environment()
    {
        await StartAsync(
            new Dictionary<string, string?> { ["QualityGrading:ApiKey"] = Sentinel + "-env" },
            [new InstanceSetting { Key = "Resend:ApiKey", SecretValue = Sentinel + "-stored" }]);

        var (getStatus, getBody) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");
        var (putStatus, putBody) = await Call(TestCurrentUserAccessor.OwnerUser, "PUT",
            $$"""{ "values": { "LyricsTranscription:ApiKey": "{{Sentinel}}-put" } }""");
        var (_, afterBody) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");

        Assert.Equal(200, getStatus);
        Assert.Equal(200, putStatus);
        foreach (var body in new[] { getBody, putBody, afterBody })
            Assert.DoesNotContain(Sentinel, body);

        var stored = Setting(afterBody, "LyricsTranscription:ApiKey");
        Assert.Equal("secret", stored.GetProperty("kind").GetString());
        Assert.Equal("saved", stored.GetProperty("source").GetString());
        Assert.True(stored.GetProperty("hasValue").GetBoolean());
        Assert.Equal(JsonValueKind.Null, stored.GetProperty("value").ValueKind);
        Assert.Equal(JsonValueKind.Null, stored.GetProperty("defaultValue").ValueKind);
        Assert.Equal("environment", Setting(afterBody, "QualityGrading:ApiKey").GetProperty("source").GetString());
    }

    [Fact]
    public async Task A_valid_save_answers_with_the_new_state_and_a_later_read_agrees()
    {
        var (status, body) = await Call(TestCurrentUserAccessor.OwnerUser, "PUT",
            """{ "values": { "QualityGrading:Model": "  my/model ", "Resend:FromAddress": "MusicHoarder <auth@example.test>" } }""");

        Assert.True(status == 200, body);
        Assert.Equal("my/model", Setting(body, "QualityGrading:Model").GetProperty("value").GetString());
        Assert.Equal("saved", Setting(body, "QualityGrading:Model").GetProperty("source").GetString());

        var (_, later) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");
        Assert.Equal(body, later);
    }

    [Fact]
    public async Task A_refused_save_answers_400_with_the_reasons_and_changes_nothing()
    {
        await StartAsync(new Dictionary<string, string?> { ["QualityGrading:Model"] = "from/the-environment" }, []);
        var (_, before) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");

        var (pinnedStatus, pinned) = await Call(TestCurrentUserAccessor.OwnerUser, "PUT",
            """{ "values": { "QualityGrading:Model": "other" } }""");
        var (halfStatus, half) = await Call(TestCurrentUserAccessor.OwnerUser, "PUT",
            """{ "values": { "Navidrome:Username": "admin" } }""");
        var (badStatus, bad) = await Call(TestCurrentUserAccessor.OwnerUser, "PUT",
            """{ "values": { "QualityGrading:BaseUrl": "nope", "Nope:Key": "x" } }""");
        var (noBodyStatus, _) = await Call(TestCurrentUserAccessor.OwnerUser, "PUT", "{}");
        var (_, after) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");

        Assert.Equal(400, pinnedStatus);
        Assert.Contains("QUALITY_GRADING_MODEL", pinned);
        Assert.Equal(400, halfStatus);
        Assert.Contains("Navidrome:BaseUrl", half);
        Assert.Equal(400, badStatus);
        Assert.Contains("QualityGrading:BaseUrl", bad);
        Assert.Contains("Nope:Key", bad);
        Assert.Equal(400, noBodyStatus);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task A_quarantined_saved_group_is_listed_under_problems()
    {
        await StartAsync([], [new InstanceSetting { Key = "Navidrome:Username", Value = "admin" }]);

        var (_, body) = await Call(TestCurrentUserAccessor.OwnerUser, "GET");

        var problem = Assert.Single(JsonDocument.Parse(body).RootElement.GetProperty("problems").EnumerateArray());
        Assert.Equal("Navidrome:Username", Assert.Single(problem.GetProperty("keys").EnumerateArray()).GetString());
        Assert.NotEmpty(problem.GetProperty("reason").GetString()!);
    }

    [Theory]
    [InlineData("GET", null)]
    [InlineData("PUT", """{ "values": { "QualityGrading:Model": "x" } }""")]
    public async Task Only_an_admin_may_use_it_not_a_member_the_demo_or_nobody(string method, string? json)
    {
        foreach (var caller in new CurrentUser?[] { TestCurrentUserAccessor.FriendUser, TestCurrentUserAccessor.DemoUser, null })
        {
            var (status, body) = await Call(caller, method, json);

            Assert.Contains(status, new[] { 401, 403 });
            Assert.DoesNotContain("QualityGrading", body);
        }
    }

    [Fact]
    public void The_general_settings_response_stays_free_of_credentials()
    {
        var names = new HashSet<string>();
        Collect(typeof(SettingsResponse), names);

        Assert.DoesNotContain(names, n => n.Contains("key", StringComparison.OrdinalIgnoreCase)
            || n.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || n.Contains("password", StringComparison.OrdinalIgnoreCase)
            || n.Contains("token", StringComparison.OrdinalIgnoreCase));

        static void Collect(Type type, HashSet<string> into)
        {
            foreach (var property in type.GetProperties())
            {
                if (!into.Add(property.Name))
                    continue;
                if (property.PropertyType.Namespace == typeof(SettingsResponse).Namespace)
                    Collect(property.PropertyType, into);
            }
        }
    }

    private sealed class WithCaller(IServiceProvider inner, ICurrentUserAccessor caller) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(ICurrentUserAccessor) ? caller : inner.GetService(serviceType);
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class NoServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }
}
