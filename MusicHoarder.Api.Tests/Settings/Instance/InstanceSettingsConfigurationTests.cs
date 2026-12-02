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

    [Fact]
    public async Task Lower_provider_reload_keeps_pin_detection_and_options_monitor_on_the_same_snapshot()
    {
        var lower = new ReloadableProvider(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/s",
            ["MusicEnricher:DestinationDirectory"] = "/d",
            ["QualityGrading:Model"] = "model-a",
        });

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        ((IConfigurationBuilder)builder.Configuration).Add(new ReloadableSource(lower));
        builder.Configuration.AddInstanceSettings();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IServer, NoServer>();
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        builder.Services.AddMusicHoarderOptions();
        builder.Services.AddInstanceSettingsServices();
        await using var app = builder.Build();

        var store = app.Services.GetRequiredService<InstanceSettingsStore>();
        var monitor = app.Services.GetRequiredService<IOptionsMonitor<QualityGradingOptions>>();
        await store.LoadAsync();
        Assert.Equal("model-a", monitor.CurrentValue.Model);
        Assert.Equal("model-a", store.Current["QualityGrading:Model"].Value);
        Assert.Equal("", monitor.CurrentValue.ApiKey);

        // 1. Pinned value changes in the lower provider -> both monitor and Settings API see model-b.
        lower.Set("QualityGrading:Model", "model-b");
        Assert.Equal("model-b", monitor.CurrentValue.Model);
        Assert.Equal("model-b", store.Current["QualityGrading:Model"].Value);
        Assert.Equal(SettingSource.Environment, store.Current["QualityGrading:Model"].Source);

        // 2. Key first supplied after startup -> no longer hidden by the overlay, and locks BaseUrl.
        lower.Set("QualityGrading:ApiKey", "late-env-key");
        Assert.Equal("late-env-key", monitor.CurrentValue.ApiKey);
        Assert.Equal(SettingSource.Environment, store.Current["QualityGrading:ApiKey"].Source);
        Assert.True(store.Current["QualityGrading:ApiKey"].HasValue);
        Assert.True(store.Current["QualityGrading:BaseUrl"].IsPinned);

        // 3. Clearing the pinned model in the lower provider restores the default in both.
        lower.Set("QualityGrading:Model", null);
        Assert.Equal(new QualityGradingOptions().Model, monitor.CurrentValue.Model);
        Assert.Equal(SettingSource.Default, store.Current["QualityGrading:Model"].Source);
    }

    [Fact]
    public async Task Real_host_with_validate_on_start_boots_when_navidrome_password_is_undecryptable_under_pinned_url()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OwnerEmail"] = "owner@example.test",
            ["MusicEnricher:SourceDirectory"] = "/s",
            ["MusicEnricher:DestinationDirectory"] = "/d",
            ["Navidrome:BaseUrl"] = "http://navidrome:4533",
        });
        builder.Configuration.AddInstanceSettings();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IServer, NoServer>();
        var dbName = Guid.NewGuid().ToString("N");
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        builder.Services.AddMusicHoarderOptions();
        builder.Services.AddInstanceSettingsServices();
        await using var app = builder.Build();

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.InstanceSettings.AddRange(
                new InstanceSetting { Key = "Navidrome:Username", Value = "admin", UpdatedAtUtc = DateTime.UtcNow },
                new InstanceSetting { Key = "Navidrome:Password", SecretValue = null, UpdatedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var store = app.Services.GetRequiredService<InstanceSettingsStore>();
        await store.LoadAsync();

        // Starting the host runs ValidateOnStart() for NavidromeOptions — must succeed.
        await app.StartAsync();
        try
        {
            var nav = app.Services.GetRequiredService<IOptionsMonitor<NavidromeOptions>>().CurrentValue;
            Assert.False(nav.Enabled);
            Assert.False(nav.IsConfigured);
            Assert.Single(store.Current.Problems);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public void Candidate_validator_disposes_its_temporary_configuration_root_so_reloads_do_not_leak_memory()
    {
        var lower = new ReloadableProvider(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/s",
            ["MusicEnricher:DestinationDirectory"] = "/d",
        });

        var config = new ConfigurationManager();
        ((IConfigurationBuilder)config).Add(new ReloadableSource(lower));
        config.AddInstanceSettings();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddMusicHoarderOptions();
        using var sp = services.BuildServiceProvider();
        // Count callbacks on the token of the configuration the validator chains from, which is
        // the one each temporary root subscribes to.
        var live = new CountingRoot(config);
        var validator = new CandidateValidator(live, sp);

        var registrationsBefore = live.LiveCallbacks;
        for (var i = 0; i < 10; i++)
        {
            var candidate = ResolvedSettings.Resolve(
                new Dictionary<string, string?>(),
                new Dictionary<string, string> { ["QualityGrading:ApiKey"] = $"rejected-secret-{i}" });
            Assert.Empty(validator.Check(candidate));
        }

        // Disposing each temporary configuration root unregisters its reload callback immediately.
        Assert.Equal(registrationsBefore, live.LiveCallbacks);
    }

    private sealed class CountingRoot(IConfigurationRoot inner) : IConfigurationRoot
    {
        private int _live;
        public int LiveCallbacks => Volatile.Read(ref _live);
        public string? this[string key] { get => inner[key]; set => inner[key] = value; }
        public IEnumerable<IConfigurationProvider> Providers => inner.Providers;
        public IEnumerable<IConfigurationSection> GetChildren() => inner.GetChildren();
        public IConfigurationSection GetSection(string key) => inner.GetSection(key);
        public void Reload() => inner.Reload();
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() =>
            new CountingToken(inner.GetReloadToken(), this);

        private sealed class CountingToken(Microsoft.Extensions.Primitives.IChangeToken token, CountingRoot owner)
            : Microsoft.Extensions.Primitives.IChangeToken
        {
            public bool HasChanged => token.HasChanged;
            public bool ActiveChangeCallbacks => token.ActiveChangeCallbacks;

            public IDisposable RegisterChangeCallback(Action<object?> callback, object? state)
            {
                Interlocked.Increment(ref owner._live);
                var registration = token.RegisterChangeCallback(callback, state);
                var released = 0;
                return new Release(() =>
                {
                    if (Interlocked.Exchange(ref released, 1) == 1) return;
                    Interlocked.Decrement(ref owner._live);
                    registration.Dispose();
                });
            }
        }

        private sealed class Release(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    private sealed class ReloadableSource(ReloadableProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }

    private sealed class ReloadableProvider : IConfigurationProvider
    {
        private readonly Dictionary<string, string?> _data;
        private TrackingToken _token = new();

        public ReloadableProvider(Dictionary<string, string?> initial) =>
            _data = new Dictionary<string, string?>(initial, StringComparer.OrdinalIgnoreCase);

        public int LiveChangeTokenCallbacks => _token.ActiveCallbacks;

        public void Set(string key, string? value)
        {
            if (value is null) _data.Remove(key);
            else _data[key] = value;

            var previous = Interlocked.Exchange(ref _token, new TrackingToken());
            previous.Trigger();
        }

        public bool TryGet(string key, out string? value) => _data.TryGetValue(key, out value);
        public void Set(string key, string? value, bool _) => Set(key, value);
        void IConfigurationProvider.Set(string key, string? value) => _data[key] = value;
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => _token;
        public void Load() { }
        public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) => earlierKeys;

        private sealed class TrackingToken : Microsoft.Extensions.Primitives.IChangeToken
        {
            private readonly CancellationTokenSource _cts = new();
            private int _active;

            public int ActiveCallbacks => Volatile.Read(ref _active);
            public bool HasChanged => _cts.IsCancellationRequested;
            public bool ActiveChangeCallbacks => true;

            public IDisposable RegisterChangeCallback(Action<object?> callback, object? state)
            {
                Interlocked.Increment(ref _active);
                var reg = _cts.Token.Register(callback, state);
                return new TrackedRegistration(this, reg);
            }

            public void Trigger() => _cts.Cancel();

            private sealed class TrackedRegistration(TrackingToken owner, CancellationTokenRegistration inner) : IDisposable
            {
                private int _disposed;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    {
                        inner.Dispose();
                        Interlocked.Decrement(ref owner._active);
                    }
                }
            }
        }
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
