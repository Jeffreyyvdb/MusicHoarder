using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings.Instance;
using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Tests.Settings.Instance;

/// <summary>How the overlay sits in a real host's configuration, which the design relies on.</summary>
public class InstanceSettingsConfigurationTests
{
    [Fact]
    public async Task In_a_real_web_application_the_overlay_is_the_last_provider_and_overrides_a_blank_environment()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/s",
            ["MusicEnricher:DestinationDirectory"] = "/d",
            ["QualityGrading:Model"] = "",
            ["QualityGrading:BaseUrl"] = "https://pinned.example.test/v1",
        });
        builder.Configuration.AddInstanceSettings();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IServer, NoServer>();
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        builder.Services.AddMusicHoarderOptions();
        builder.Services.AddInstanceSettingsServices();
        await using var app = builder.Build();

        var root = Assert.IsAssignableFrom<IConfigurationRoot>(app.Services.GetRequiredService<IConfiguration>());
        Assert.IsType<InstanceSettingsConfigurationProvider>(root.Providers.Last());
        var store = app.Services.GetRequiredService<InstanceSettingsStore>();
        await store.LoadAsync();

        var options = app.Services.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>().CurrentValue;
        Assert.Equal(new QualityGradingOptions().Model, options.Model);
        Assert.Equal("https://pinned.example.test/v1", options.BaseUrl);
    }

    [Fact]
    public async Task A_save_through_a_real_host_reaches_a_monitor_that_was_resolved_before_it()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/s",
            ["MusicEnricher:DestinationDirectory"] = "/d",
        });
        builder.Configuration.AddInstanceSettings();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IServer, NoServer>();
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        builder.Services.AddMusicHoarderOptions();
        builder.Services.AddInstanceSettingsServices();
        await using var app = builder.Build();
        var monitor = app.Services.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>();
        Assert.Equal("", monitor.CurrentValue.ApiKey);
        var store = app.Services.GetRequiredService<InstanceSettingsStore>();
        await store.LoadAsync();

        Assert.True(SettingsEdit.TryParse(new Dictionary<string, string?> { ["QualityGrading:ApiKey"] = "k" }, out var edit, out _));
        Assert.IsType<SaveResult.Saved>(await store.SaveAsync(edit));

        Assert.Equal("k", monitor.CurrentValue.ApiKey);
    }

    [Fact]
    public void Without_the_overlay_the_store_refuses_to_exist()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddInstanceSettingsServices();
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<InstanceSettingsStore>());

        Assert.Contains("AddInstanceSettings", ex.Message);
    }

    /// <summary>WebApplication wants a server to exist; nothing here listens.</summary>
    private sealed class NoServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }
}
