using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Settings.Instance;

/// <summary>
/// The real pieces wired as the app wires them: a configuration manager with the overlay added last,
/// the real options registrations (<c>AddMusicHoarderOptions</c>) and validators, the real store over
/// an EF InMemory database. A "restart" is another harness over the same database.
/// </summary>
internal sealed class InstanceSettingsHarness : IDisposable
{
    /// <summary>Valid for <c>MusicEnricherOptions</c>, which refuses to bind without them.</summary>
    private static readonly Dictionary<string, string?> RequiredEnvironment = new()
    {
        ["MusicEnricher:SourceDirectory"] = "/music/source",
        ["MusicEnricher:DestinationDirectory"] = "/music/destination",
    };

    private readonly ServiceProvider _services;
    private readonly ListLoggerProvider _logs;
    private readonly IDisposable _reloadSubscription;
    private int _reloads;

    public ConfigurationManager Configuration { get; }
    public InstanceSettingsStore Store { get; }
    public string DatabaseName { get; }

    /// <summary>The same wiring in a real host: the overlay, the options and the store over an empty database.</summary>
    public static void AddTo(WebApplicationBuilder builder)
    {
        builder.Configuration.AddInstanceSettings();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IServer, NoServer>();
        var database = Guid.NewGuid().ToString("N");
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddMusicHoarderOptions();
        builder.Services.AddInstanceSettingsServices();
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

    private InstanceSettingsHarness(
        IReadOnlyDictionary<string, string?> environment, IEnumerable<InstanceSetting>? storedRows, string databaseName)
    {
        DatabaseName = databaseName;
        _logs = new ListLoggerProvider();

        Configuration = new ConfigurationManager();
        Configuration.AddInMemoryCollection(RequiredEnvironment);
        Configuration.AddInMemoryCollection(environment);
        Configuration.AddInstanceSettings();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Configuration);
        services.AddLogging(b => b.AddProvider(_logs));
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(databaseName));
        services.AddMusicHoarderOptions();
        services.AddInstanceSettingsServices();
        _services = services.BuildServiceProvider();

        if (storedRows is not null)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.InstanceSettings.AddRange(storedRows);
            db.SaveChanges();
        }

        // The app resolves its monitors before saved values arrive. Resolving them all first keeps
        // that order, so a reload reaches each one.
        foreach (var type in OptionsTypes)
            _ = MonitorOf(type);

        Store = _services.GetRequiredService<InstanceSettingsStore>();
        _reloadSubscription = ChangeToken.OnChange(((IConfiguration)Configuration).GetReloadToken, () => Interlocked.Increment(ref _reloads));
    }

    /// <summary>Every options type the catalog touches, in catalog order.</summary>
    public static IReadOnlyList<Type> OptionsTypes { get; } =
        [.. InstanceSettingsCatalog.All.Select(d => d.OptionsType).Distinct()];

    public static InstanceSettingsHarness Create(
        IReadOnlyDictionary<string, string?>? environment = null,
        IEnumerable<InstanceSetting>? storedRows = null,
        string? databaseName = null) =>
        new(environment ?? new Dictionary<string, string?>(), storedRows, databaseName ?? Guid.NewGuid().ToString("N"));

    /// <summary>The same database after a restart: new configuration, new store, rows kept.</summary>
    public InstanceSettingsHarness Restart(IReadOnlyDictionary<string, string?>? environment = null) =>
        new(environment ?? new Dictionary<string, string?>(), null, DatabaseName);

    internal CandidateValidator Validator => _services.GetRequiredService<CandidateValidator>();

    public int Reloads => Volatile.Read(ref _reloads);

    public IReadOnlyList<string> LogLines => _logs.Lines;

    public T Options<T>() where T : class => ((IOptionsMonitor<T>)MonitorOf(typeof(T))).CurrentValue;

    /// <summary>The current options object of a catalog options type; throws as a reader would.</summary>
    public object OptionsOf(Type type)
    {
        var monitor = MonitorOf(type);
        return monitor.GetType().GetProperty(nameof(IOptionsMonitor<object>.CurrentValue))!.GetValue(monitor)!;
    }

    /// <summary>The effective value a reader of the options class sees for a catalog key.</summary>
    public string? ReaderValue(SettingDefinition def) =>
        (string?)OptionsOf(def.OptionsType).GetType().GetProperty(def.PropertyName)!.GetValue(OptionsOf(def.OptionsType));

    public Task<SaveResult> Save(params (string Key, string? Value)[] values)
    {
        var wire = values.ToDictionary(v => v.Key, v => v.Value);
        Assert.True(SettingsEdit.TryParse(wire, out var edit, out var errors),
            "The test's own input is not a parseable edit: " + string.Join("; ", errors.Select(e => e.Message)));
        return Store.SaveAsync(edit);
    }

    public IReadOnlyList<InstanceSetting> Rows()
    {
        using var scope = _services.CreateScope();
        return [.. scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InstanceSettings.AsNoTracking()];
    }

    public void Dispose()
    {
        _reloadSubscription.Dispose();
        _services.Dispose();
    }

    private object MonitorOf(Type optionsType) =>
        _services.GetRequiredService(typeof(IOptionsMonitor<>).MakeGenericType(optionsType));

    /// <summary>A value that passes the boundary parse for the setting's kind.</summary>
    public static string ValidValue(SettingDefinition def, string tag = "a") => def.Kind switch
    {
        SettingKind.Url => $"https://{tag}.example.test/{def.PropertyName.ToLowerInvariant()}",
        SettingKind.Email => $"{tag}@example.test",
        SettingKind.Secret => $"secret-{tag}-{def.PropertyName}",
        SettingKind.Path => $"/{tag}/{def.PropertyName.ToLowerInvariant()}",
        _ => $"value-{tag}-{def.PropertyName}",
    };

    /// <summary>Valid values for every setting of the definition's options type, so a group that must
    /// be saved whole (Navidrome) is.</summary>
    public static (string Key, string? Value)[] ValidGroupOf(SettingDefinition def, string tag = "a") =>
        [.. InstanceSettingsCatalog.All.Where(d => d.OptionsType == def.OptionsType).Select(d => (d.Key, (string?)ValidValue(d, tag)))];

    public static TheoryData<string> AllKeys() => new([.. InstanceSettingsCatalog.All.Select(d => d.Key)]);

    public static SettingDefinition Def(string key) => InstanceSettingsCatalog.Find(key)!;
}
