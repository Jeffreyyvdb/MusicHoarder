using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Tests.Providers;

public class ProviderRegistryTests
{
    [Fact]
    public async Task ProviderRoutesRequireAdminAndBindEncodedModuleIds()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/source",
            ["MusicEnricher:DestinationDirectory"] = "/dest",
            ["Auth:OwnerEmail"] = TestCurrentUserAccessor.OwnerUser.Email,
        });
        builder.Services.AddMusicHoarderServices();
        builder.Services.RemoveAll<IHostedService>();
        var dbName = "provider-routes-" + Guid.NewGuid();
        builder.Services.AddDbContext<MusicHoarderDbContext>(options => options.UseInMemoryDatabase(dbName));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserAccessor>(services => new TestCurrentUserAccessor(
            services.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers["X-Test-Role"].ToString() switch
            {
                "admin" => TestCurrentUserAccessor.OwnerUser,
                "demo" => TestCurrentUserAccessor.DemoUser,
                "member" => TestCurrentUserAccessor.FriendUser,
                _ => null,
            }));

        await using var app = builder.Build();
        app.MapSettingsEndpoints();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string catalogPath = "/api/settings/providers";
        const string modulePath = catalogPath + "/lyrics%3Alrclib";

        foreach (var (role, expected) in new[]
        {
            ("anonymous", HttpStatusCode.Unauthorized),
            ("demo", HttpStatusCode.Forbidden),
            ("member", HttpStatusCode.Forbidden),
            ("admin", HttpStatusCode.OK),
        })
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, catalogPath);
            get.Headers.Add("X-Test-Role", role);
            using var catalog = await http.SendAsync(get);
            Assert.Equal(expected, catalog.StatusCode);

            using var put = new HttpRequestMessage(HttpMethod.Put, modulePath)
            {
                Content = JsonContent.Create(new { enabled = false }),
            };
            put.Headers.Add("X-Test-Role", role);
            using var updated = await http.SendAsync(put);
            Assert.Equal(expected, updated.StatusCode);
        }

        Assert.False(await app.Services.GetRequiredService<IProviderRegistry>()
            .IsEnabledAsync(ProviderModuleIds.LyricsLrcLib));
    }

    [Fact]
    public async Task SetEnabledAsync_PersistsAcrossFreshRegistryInstances_AndNullResetsToDefault()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var descriptors = new IProviderDescriptor[]
        {
            Descriptor(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, "Spotify", 100, true),
            Descriptor(ProviderModuleIds.CoverDeezer, ProviderCategory.AlbumCover, "Deezer", 200, false),
        };

        var registry1 = CreateRegistry(dbName, descriptors);

        var disabled = await registry1.SetEnabledAsync(ProviderModuleIds.CoverSpotify, false);
        Assert.NotNull(disabled);
        Assert.False(disabled.Enabled);
        Assert.True(disabled.EnabledOverridden);
        Assert.False(await registry1.IsEnabledAsync(ProviderModuleIds.CoverSpotify));

        var enabled = await registry1.SetEnabledAsync(ProviderModuleIds.CoverDeezer, true);
        Assert.NotNull(enabled);
        Assert.True(enabled.Enabled);
        Assert.True(enabled.EnabledOverridden);

        // A brand-new registry against the same database observes the persisted overrides.
        var registry2 = CreateRegistry(dbName, descriptors);
        Assert.False(await registry2.IsEnabledAsync(ProviderModuleIds.CoverSpotify));
        Assert.True(await registry2.IsEnabledAsync(ProviderModuleIds.CoverDeezer));

        // Setting enabled: null reverts to DefaultEnabled and prunes the now-empty DB row.
        var reset = await registry2.SetEnabledAsync(ProviderModuleIds.CoverSpotify, null);
        Assert.NotNull(reset);
        Assert.True(reset.Enabled);
        Assert.False(reset.EnabledOverridden);

        await using var db = CreateDb(dbName);
        Assert.Null(await db.ProviderModuleSettings.FindAsync(ProviderModuleIds.CoverSpotify));
        Assert.NotNull(await db.ProviderModuleSettings.FindAsync(ProviderModuleIds.CoverDeezer));
    }

    [Fact]
    public async Task LegacyRuntimeSettings_BridgesReadAndWriteThroughForEnrichmentAndGrading()
    {
        var dbName = Guid.NewGuid().ToString("N");

        // Seed a pre-existing RuntimeSettings row from before ProviderModuleSettings existed.
        await using (var seedDb = CreateDb(dbName))
        {
            seedDb.RuntimeSettings.Add(new RuntimeSettings
            {
                Id = 1,
                EnableDeezerProvider = false,
                QualityGradingEnabled = false,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await seedDb.SaveChangesAsync();
        }

        var descriptors = new IProviderDescriptor[]
        {
            Descriptor(ProviderModuleIds.EnrichmentAcoustId, ProviderCategory.Enrichment, "AcoustID", 100, true),
            Descriptor(ProviderModuleIds.EnrichmentDeezer, ProviderCategory.Enrichment, "Deezer", 400, true),
            Descriptor(ProviderModuleIds.AiGradingChat, ProviderCategory.AiGrading, "AI Grader", 100, true, supportsOrdering: false),
        };

        var registry = CreateRegistry(dbName, descriptors);
        var runtimeSettings = new RuntimeSettingsService(
            new DbNameScopeFactory(dbName),
            new StaticOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                EnableDeezerProvider = true,
            }),
            new StaticOptionsMonitor<QualityGradingOptions>(new QualityGradingOptions { Enabled = true }),
            new StaticOptionsMonitor<LyricsTimingOptions>(new LyricsTimingOptions()),
            registry);

        // Registry honors legacy RuntimeSettings overrides immediately.
        var enrichmentStates = await registry.GetCategoryAsync(ProviderCategory.Enrichment);
        var deezerState = enrichmentStates.Single(s => s.Id == ProviderModuleIds.EnrichmentDeezer);
        Assert.False(deezerState.Enabled);
        Assert.True(deezerState.EnabledOverridden);
        Assert.False(await registry.IsEnabledAsync(ProviderModuleIds.AiGradingChat));

        // Updating via ProviderRegistry mirrors into RuntimeSettings and invalidates RuntimeSettingsService cache.
        await registry.SetEnabledAsync(ProviderModuleIds.EnrichmentDeezer, true);
        await registry.SetEnabledAsync(ProviderModuleIds.AiGradingChat, true);

        var afterRegistryWrite = await runtimeSettings.GetAsync();
        Assert.True(afterRegistryWrite.EnableDeezerProvider);
        Assert.True(afterRegistryWrite.QualityGradingEnabled);

        await using (var checkDb = CreateDb(dbName))
        {
            var legacyRow = await checkDb.RuntimeSettings.SingleAsync();
            Assert.True(legacyRow.EnableDeezerProvider);
            Assert.True(legacyRow.QualityGradingEnabled);
        }

        // Updating via legacy RuntimeSettingsService flows back into ProviderRegistry.
        await runtimeSettings.UpdateAsync(new RuntimeSettingsUpdate
        {
            EnableAcoustIdProvider = false,
            QualityGradingEnabled = false,
        });

        Assert.False(await registry.IsEnabledAsync(ProviderModuleIds.EnrichmentAcoustId));
        Assert.False(await registry.IsEnabledAsync(ProviderModuleIds.AiGradingChat));
    }

    [Fact]
    public async Task ReorderCategoryAsync_PersistsOrderAndAppendsOmittedOrderableProviders()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var descriptors = new IProviderDescriptor[]
        {
            Descriptor(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, "Spotify", 100, true),
            Descriptor(ProviderModuleIds.CoverArtArchive, ProviderCategory.AlbumCover, "CAA", 200, true),
            Descriptor(ProviderModuleIds.CoverDeezer, ProviderCategory.AlbumCover, "Deezer", 300, true),
            Descriptor(ProviderModuleIds.CoverAppleMusic, ProviderCategory.AlbumCover, "Apple", 400, true),
        };

        var registry1 = CreateRegistry(dbName, descriptors);

        // Partial order puts Apple & Deezer first; Spotify & CAA retain their prior relative order after.
        var reordered = await registry1.ReorderCategoryAsync(
            ProviderCategory.AlbumCover,
            [ProviderModuleIds.CoverAppleMusic, ProviderModuleIds.CoverDeezer]);

        Assert.Equal(
            [
                ProviderModuleIds.CoverAppleMusic,
                ProviderModuleIds.CoverDeezer,
                ProviderModuleIds.CoverSpotify,
                ProviderModuleIds.CoverArtArchive,
            ],
            reordered.Select(s => s.Id).ToArray());
        Assert.All(reordered, s => Assert.True(s.PriorityOverridden));

        // Persists across a fresh registry instance.
        var registry2 = CreateRegistry(dbName, descriptors);
        var persisted = await registry2.GetCategoryAsync(ProviderCategory.AlbumCover);
        Assert.Equal(
            [
                ProviderModuleIds.CoverAppleMusic,
                ProviderModuleIds.CoverDeezer,
                ProviderModuleIds.CoverSpotify,
                ProviderModuleIds.CoverArtArchive,
            ],
            persisted.Select(s => s.Id).ToArray());
    }

    [Fact]
    public async Task ReorderCategoryAsync_RejectsInvalidInputsAndNonOrderableModules()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var registry = CreateRegistry(dbName, [
            Descriptor(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, "LRCLIB", 100, true, supportsOrdering: true),
            Descriptor(ProviderModuleIds.LyricsGenius, ProviderCategory.Lyrics, "Genius", 200, true, supportsOrdering: true),
            Descriptor(ProviderModuleIds.LyricsAiTranscription, ProviderCategory.Lyrics, "AI Sync", 300, true, supportsOrdering: false),
            Descriptor(ProviderModuleIds.MusicVideoYouTube, ProviderCategory.MusicVideo, "YouTube", 100, true, supportsOrdering: false),
            Descriptor(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, "Spotify", 100, true, supportsOrdering: true),
        ]);

        // Category does not support ordering at all
        await Assert.ThrowsAsync<ArgumentException>(() =>
            registry.ReorderCategoryAsync(ProviderCategory.MusicVideo, [ProviderModuleIds.MusicVideoYouTube]));

        // Empty list
        await Assert.ThrowsAsync<ArgumentException>(() =>
            registry.ReorderCategoryAsync(ProviderCategory.Lyrics, []));

        // Unknown module id
        await Assert.ThrowsAsync<ArgumentException>(() =>
            registry.ReorderCategoryAsync(ProviderCategory.Lyrics, ["lyrics:nope"]));

        // Module from another category
        await Assert.ThrowsAsync<ArgumentException>(() =>
            registry.ReorderCategoryAsync(ProviderCategory.Lyrics, [ProviderModuleIds.CoverSpotify]));

        // Non-orderable module inside an orderable category (AI Transcription in Lyrics)
        await Assert.ThrowsAsync<ArgumentException>(() =>
            registry.ReorderCategoryAsync(ProviderCategory.Lyrics, [ProviderModuleIds.LyricsAiTranscription]));

        // Reordering only the orderable modules in Lyrics succeeds and keeps AI Transcription after them
        var lyrics = await registry.ReorderCategoryAsync(
            ProviderCategory.Lyrics, [ProviderModuleIds.LyricsGenius, ProviderModuleIds.LyricsLrcLib]);
        Assert.Equal(
            [ProviderModuleIds.LyricsGenius, ProviderModuleIds.LyricsLrcLib, ProviderModuleIds.LyricsAiTranscription],
            lyrics.Select(s => s.Id).ToArray());
    }

    [Fact]
    public async Task ResetCategoryAsync_ClearsOnlyTargetCategoryOverrides()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var descriptors = new IProviderDescriptor[]
        {
            Descriptor(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, "Spotify", 100, true),
            Descriptor(ProviderModuleIds.CoverDeezer, ProviderCategory.AlbumCover, "Deezer", 200, true),
            Descriptor(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, "LRCLIB", 100, true),
        };

        var registry = CreateRegistry(dbName, descriptors);
        await registry.SetEnabledAsync(ProviderModuleIds.CoverSpotify, false);
        await registry.ReorderCategoryAsync(ProviderCategory.AlbumCover, [ProviderModuleIds.CoverDeezer, ProviderModuleIds.CoverSpotify]);
        await registry.SetEnabledAsync(ProviderModuleIds.LyricsLrcLib, false);

        var reset = await registry.ResetCategoryAsync(ProviderCategory.AlbumCover);
        Assert.Equal([ProviderModuleIds.CoverSpotify, ProviderModuleIds.CoverDeezer], reset.Select(s => s.Id).ToArray());
        Assert.All(reset, s =>
        {
            Assert.True(s.Enabled);
            Assert.False(s.EnabledOverridden);
            Assert.False(s.PriorityOverridden);
        });

        // Lyrics override remains untouched.
        Assert.False(await registry.IsEnabledAsync(ProviderModuleIds.LyricsLrcLib));
    }

    [Fact]
    public async Task ObservedChangeSurvivesToggleBeforeWaitAndResetPreservesSearchTimestamp()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var descriptors = new[]
        {
            Descriptor(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, "LRCLIB", 100, true),
        };
        var registry = CreateRegistry(dbName, descriptors);
        await registry.SetEnabledAsync(ProviderModuleIds.LyricsLrcLib, false);
        var observedChange = registry.ObserveChanges(ProviderCategory.Lyrics);
        await registry.ResetCategoryAsync(ProviderCategory.Lyrics);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.True(await registry.WaitForChangeOrDelayAsync(
            ProviderCategory.Lyrics, TimeSpan.FromMinutes(10), cts.Token, observedChange));

        var freshRegistry = CreateRegistry(dbName, descriptors);
        Assert.True(await freshRegistry.IsEnabledAsync(ProviderModuleIds.LyricsLrcLib));
        Assert.NotNull(await freshRegistry.GetLatestChangeAsync([ProviderModuleIds.LyricsLrcLib]));
    }

    [Fact]
    public async Task WaitForChangeOrDelayAsync_WakesImmediatelyWhenCategoryChanges()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var registry = CreateRegistry(dbName, [
            Descriptor(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, "Spotify", 100, true),
            Descriptor(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, "LRCLIB", 100, true),
        ]);

        ProviderCategory? notified = null;
        registry.Changed += c => notified = c;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waitTask = registry.WaitForChangeOrDelayAsync(ProviderCategory.AlbumCover, TimeSpan.FromMinutes(10), cts.Token);

        // Changing an unrelated category should not complete the AlbumCover wait.
        await registry.SetEnabledAsync(ProviderModuleIds.LyricsLrcLib, false);
        Assert.False(waitTask.IsCompleted);

        // Changing AlbumCover wakes the wait immediately.
        await registry.SetEnabledAsync(ProviderModuleIds.CoverSpotify, false);
        var wokeWithoutCancellation = await waitTask;
        Assert.True(wokeWithoutCancellation);
        Assert.Equal(ProviderCategory.AlbumCover, notified);
    }

    [Fact]
    public async Task AddProviderModules_RegistersEveryCategoryAndExpectedModuleId()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MusicEnricher:SourceDirectory"] = "/tmp/mh-test-src",
                ["MusicEnricher:DestinationDirectory"] = "/tmp/mh-test-dst",
                ["ConnectionStrings:musichoarderdb"] = "Host=localhost;Database=unused",
            })
            .Build();

        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddMusicHoarderServices();

        // Swap out Postgres DbContext for in-memory so GetAllAsync can execute cleanly.
        var dbDescriptors = services
            .Where(d => d.ServiceType == typeof(DbContextOptions<MusicHoarderDbContext>) || d.ServiceType == typeof(MusicHoarderDbContext))
            .ToList();
        foreach (var d in dbDescriptors) services.Remove(d);
        var dbName = Guid.NewGuid().ToString("N");
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));

        await using var sp = services.BuildServiceProvider();
        var registry = sp.GetRequiredService<IProviderRegistry>();
        var states = await registry.GetAllAsync();
        Assert.IsType<ExternalCoverArtFetcher>(sp.GetRequiredService<IExternalCoverArtFetcher>());

        // Every defined ProviderCategory has at least one registered module.
        foreach (var category in Enum.GetValues<ProviderCategory>())
        {
            Assert.Contains(states, s => s.Category == category);
        }

        // All canonical module IDs are registered and unique.
        var ids = states.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(states.Count, ids.Count);

        string[] expectedIds =
        [
            ProviderModuleIds.EnrichmentAcoustId,
            ProviderModuleIds.EnrichmentMusicBrainz,
            ProviderModuleIds.EnrichmentSpotify,
            ProviderModuleIds.EnrichmentDeezer,
            ProviderModuleIds.EnrichmentAppleMusic,
            ProviderModuleIds.EnrichmentTracker,
            ProviderModuleIds.EnrichmentYeTracker,
            ProviderModuleIds.TracklistMusicBrainz,
            ProviderModuleIds.TracklistSpotify,
            ProviderModuleIds.TracklistDeezer,
            ProviderModuleIds.TracklistAppleMusic,
            ProviderModuleIds.TracklistYeTracker,
            ProviderModuleIds.LyricsLrcLib,
            ProviderModuleIds.LyricsAppleMusic,
            ProviderModuleIds.LyricsGenius,
            ProviderModuleIds.LyricsAiTranscription,
            ProviderModuleIds.LyricsGeminiTranscription,
            ProviderModuleIds.LyricsAiTranslation,
            ProviderModuleIds.CoverSpotify,
            ProviderModuleIds.CoverArtArchive,
            ProviderModuleIds.CoverDeezer,
            ProviderModuleIds.CoverAppleMusic,
            ProviderModuleIds.ArtistImageSpotify,
            ProviderModuleIds.ArtistImageDeezer,
            ProviderModuleIds.DownloadSpotiFlac,
            ProviderModuleIds.DownloadSlskd,
            ProviderModuleIds.DownloadYtDlp,
            ProviderModuleIds.UpgradeSpotiFlac,
            ProviderModuleIds.UpgradeSlskd,
            ProviderModuleIds.UpgradeYtDlp,
            ProviderModuleIds.MusicVideoYouTube,
            ProviderModuleIds.CatalogDeezer,
            ProviderModuleIds.CatalogYouTube,
            ProviderModuleIds.ArtistDiscographyDeezer,
            ProviderModuleIds.CleanEditITunes,
            ProviderModuleIds.CleanEditDeezer,
            ProviderModuleIds.AiGradingChat,
            ProviderModuleIds.AiGradingJev,
            ProviderModuleIds.IntegrationDiscoverArchive,
            ProviderModuleIds.IntegrationNavidrome,
            ProviderModuleIds.IntegrationSpotifyLikes,
        ];
        // Note: count matches expectedIds.Length
        Assert.Equal(expectedIds.Length, ids.Count);
        foreach (var id in expectedIds)
        {
            Assert.Contains(id, ids);
        }
    }

    // genius.com answers datacenter addresses with a Cloudflare 403, so a hosted instance must not ask it
    // unless its operator turns it on.
    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    public async Task AddProviderModules_GeniusLyricsAreOffUnlessConfigured(string? configured, bool expected)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MusicEnricher:SourceDirectory"] = "/tmp/mh-test-src",
                ["MusicEnricher:DestinationDirectory"] = "/tmp/mh-test-dst",
                ["MusicEnricher:EnableGeniusLyrics"] = configured,
                ["ConnectionStrings:musichoarderdb"] = "Host=localhost;Database=unused",
            })
            .Build();

        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddMusicHoarderServices();
        foreach (var d in services
            .Where(d => d.ServiceType == typeof(DbContextOptions<MusicHoarderDbContext>) || d.ServiceType == typeof(MusicHoarderDbContext))
            .ToList())
        {
            services.Remove(d);
        }
        var dbName = Guid.NewGuid().ToString("N");
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));

        await using var sp = services.BuildServiceProvider();
        var registry = sp.GetRequiredService<IProviderRegistry>();

        Assert.Equal(expected, await registry.IsEnabledAsync(ProviderModuleIds.LyricsGenius));
    }

    [Fact]
    public async Task SettingsEndpoints_ProvidersCrudAndValidation()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var registry = CreateRegistry(dbName, [
            Descriptor(ProviderModuleIds.CoverSpotify, ProviderCategory.AlbumCover, "Spotify", 100, true),
            Descriptor(ProviderModuleIds.CoverDeezer, ProviderCategory.AlbumCover, "Deezer", 200, true),
        ]);

        // GET catalog
        var getResult = Assert.IsType<Ok<ProviderCatalogResponse>>(
            await SettingsEndpoints.GetProviders(registry, CancellationToken.None));
        var coverCat = Assert.Single(getResult.Value!.Categories);
        Assert.Equal("albumCover", coverCat.Id);
        Assert.True(coverCat.SupportsOrdering);
        Assert.Equal([ProviderModuleIds.CoverSpotify, ProviderModuleIds.CoverDeezer], coverCat.Providers.Select(p => p.Id));

        // PUT toggle
        var toggleResult = Assert.IsType<Ok<ProviderModuleDto>>(
            await SettingsEndpoints.UpdateProvider(
                ProviderModuleIds.CoverSpotify,
                new UpdateProviderModuleRequest(false),
                registry,
                CancellationToken.None));
        Assert.False(toggleResult.Value!.Enabled);
        Assert.True(toggleResult.Value.EnabledOverridden);

        // PUT unknown id -> 404
        var missingResult = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(
            await SettingsEndpoints.UpdateProvider(
                "cover:missing", new UpdateProviderModuleRequest(false), registry, CancellationToken.None));
        Assert.Equal(404, missingResult.StatusCode);

        // PUT reorder
        var reorderResult = Assert.IsType<Ok<ProviderCategoryDto>>(
            await SettingsEndpoints.ReorderCategory(
                "albumCover",
                new ReorderProviderCategoryRequest([ProviderModuleIds.CoverDeezer, ProviderModuleIds.CoverSpotify]),
                registry,
                CancellationToken.None));
        Assert.Equal([ProviderModuleIds.CoverDeezer, ProviderModuleIds.CoverSpotify], reorderResult.Value!.Providers.Select(p => p.Id));

        // PUT invalid category -> 404; invalid body -> 400
        var unknownCat = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(
            await SettingsEndpoints.ReorderCategory(
                "not-a-category", new ReorderProviderCategoryRequest([ProviderModuleIds.CoverDeezer]), registry, CancellationToken.None));
        Assert.Equal(404, unknownCat.StatusCode);

        var badOrder = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(
            await SettingsEndpoints.ReorderCategory(
                "albumCover", new ReorderProviderCategoryRequest(["cover:wrong"]), registry, CancellationToken.None));
        Assert.Equal(400, badOrder.StatusCode);

        // POST reset
        var resetResult = Assert.IsType<Ok<ProviderCategoryDto>>(
            await SettingsEndpoints.ResetCategory("albumCover", registry, CancellationToken.None));
        Assert.Equal([ProviderModuleIds.CoverSpotify, ProviderModuleIds.CoverDeezer], resetResult.Value!.Providers.Select(p => p.Id));
        Assert.All(resetResult.Value.Providers, p =>
        {
            Assert.True(p.Enabled);
            Assert.False(p.EnabledOverridden);
            Assert.False(p.PriorityOverridden);
        });
    }

    [Theory]
    [InlineData("", "", "Gemini API key")]
    [InlineData("", "whisper-key", "Gemini API key")]
    [InlineData("gemini-key", "", "Whisper API key")]
    [InlineData("gemini-key", "whisper-key", null)]
    public async Task Gemini_transcription_is_ready_only_with_the_whisper_credentials_it_runs_behind(
        string geminiKey, string whisperKey, string? missing)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MusicEnricher:SourceDirectory"] = "/tmp/mh-test-src",
                ["MusicEnricher:DestinationDirectory"] = "/tmp/mh-test-dst",
                ["ConnectionStrings:musichoarderdb"] = "Host=localhost;Database=unused",
                ["LyricsTranscription:ApiKey"] = whisperKey,
                ["LyricsTranscription:GeminiApiKey"] = geminiKey,
            })
            .Build());
        services.AddLogging();
        services.AddMusicHoarderServices();
        await using var sp = services.BuildServiceProvider();

        var readiness = await sp.GetServices<IProviderDescriptor>()
            .Single(d => d.Id == ProviderModuleIds.LyricsGeminiTranscription)
            .CheckReadinessAsync(CancellationToken.None);

        Assert.Equal(missing is null, readiness.IsReady);
        if (missing is not null)
            Assert.Contains(missing, readiness.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsEndpoints_GetProviders_MapsReadinessSettingsTargetsAndPlainLanguageCopy()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MusicEnricher:SourceDirectory"] = "/tmp/mh-test-src",
                ["MusicEnricher:DestinationDirectory"] = "/tmp/mh-test-dst",
                ["MusicEnricher:EnableWishlistDownloads"] = "false",
                ["ConnectionStrings:musichoarderdb"] = "Host=localhost;Database=unused",
            })
            .Build();

        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddMusicHoarderServices();
        foreach (var d in services
            .Where(d => d.ServiceType == typeof(DbContextOptions<MusicHoarderDbContext>) || d.ServiceType == typeof(MusicHoarderDbContext))
            .ToList())
        {
            services.Remove(d);
        }
        var dbName = Guid.NewGuid().ToString("N");
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));

        await using var sp = services.BuildServiceProvider();
        var registry = sp.GetRequiredService<IProviderRegistry>();

        var result = Assert.IsType<Ok<ProviderCatalogResponse>>(
            await SettingsEndpoints.GetProviders(registry, CancellationToken.None));
        var byId = result.Value!.Categories
            .SelectMany(c => c.Providers)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);

        // Live-editable providers expose typed Settings deep-link targets and plain-language reasons.
        Assert.Multiple(() =>
        {
            var acoustId = byId[ProviderModuleIds.EnrichmentAcoustId];
            Assert.False(acoustId.Ready);
            Assert.Equal("instance", acoustId.SettingsTab);
            Assert.Equal("acoustid", acoustId.SettingsGroup);
            Assert.DoesNotContain("MusicEnricher:AcoustIdApiKey", acoustId.ReadinessReason ?? "", StringComparison.Ordinal);

            foreach (var spotifyId in new[]
            {
                ProviderModuleIds.EnrichmentSpotify,
                ProviderModuleIds.TracklistSpotify,
                ProviderModuleIds.CoverSpotify,
                ProviderModuleIds.ArtistImageSpotify,
            })
            {
                var spotify = byId[spotifyId];
                Assert.False(spotify.Ready);
                Assert.Equal("sources", spotify.SettingsTab);
                Assert.Null(spotify.SettingsGroup);
            }

            var transcription = byId[ProviderModuleIds.LyricsAiTranscription];
            Assert.False(transcription.Ready);
            Assert.Equal("instance", transcription.SettingsTab);
            Assert.Equal("lyrics", transcription.SettingsGroup);
            Assert.DoesNotContain("LyricsTranscription:ApiKey", transcription.ReadinessReason ?? "", StringComparison.Ordinal);

            var translation = byId[ProviderModuleIds.LyricsAiTranslation];
            Assert.False(translation.Ready);
            Assert.Equal("instance", translation.SettingsTab);
            Assert.Equal("ai-grading", translation.SettingsGroup);
            Assert.DoesNotContain("QualityGrading:ApiKey", translation.ReadinessReason ?? "", StringComparison.Ordinal);

            var aiChat = byId[ProviderModuleIds.AiGradingChat];
            Assert.False(aiChat.Ready);
            Assert.Equal("instance", aiChat.SettingsTab);
            Assert.Equal("ai-grading", aiChat.SettingsGroup);
            Assert.DoesNotContain("QualityGrading:ApiKey", aiChat.ReadinessReason ?? "", StringComparison.Ordinal);

            var aiJev = byId[ProviderModuleIds.AiGradingJev];
            Assert.False(aiJev.Ready);
            Assert.Equal("instance", aiJev.SettingsTab);
            Assert.Equal("ai-grading", aiJev.SettingsGroup);
            Assert.Contains("JevGrading:Models", aiJev.ReadinessReason ?? "", StringComparison.Ordinal);

            var navidrome = byId[ProviderModuleIds.IntegrationNavidrome];
            Assert.False(navidrome.Ready);
            Assert.Equal("instance", navidrome.SettingsTab);
            Assert.Equal("navidrome", navidrome.SettingsGroup);
            Assert.DoesNotContain("Navidrome:BaseUrl", navidrome.ReadinessReason ?? "", StringComparison.Ordinal);

            // Server-only providers keep their config key names and do not link to Settings.
            foreach (var flacId in new[] { ProviderModuleIds.DownloadSpotiFlac, ProviderModuleIds.UpgradeSpotiFlac })
            {
                var flac = byId[flacId];
                Assert.False(flac.Ready);
                Assert.Null(flac.SettingsTab);
                Assert.Null(flac.SettingsGroup);
                Assert.Contains("StreamingFlac:SidecarUrl", flac.ReadinessReason ?? "", StringComparison.Ordinal);
            }

            foreach (var slskdId in new[] { ProviderModuleIds.DownloadSlskd, ProviderModuleIds.UpgradeSlskd })
            {
                var slskd = byId[slskdId];
                Assert.False(slskd.Ready);
                Assert.Null(slskd.SettingsTab);
                Assert.Null(slskd.SettingsGroup);
                Assert.Contains("Slskd:BaseUrl", slskd.ReadinessReason ?? "", StringComparison.Ordinal);
            }

            var ytDlp = byId[ProviderModuleIds.DownloadYtDlp];
            Assert.False(ytDlp.Ready);
            Assert.Null(ytDlp.SettingsTab);
            Assert.Null(ytDlp.SettingsGroup);
        });
    }

    [Fact]
    public async Task AddProviderModules_DownloadAndUpgradePairs_StayAlignedAcrossOptionChanges()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MusicEnricher:SourceDirectory"] = "/tmp/mh-test-src",
                ["MusicEnricher:DestinationDirectory"] = "/tmp/mh-test-dst",
                ["ConnectionStrings:musichoarderdb"] = "Host=localhost;Database=unused",
                ["MusicEnricher:DownloadProviders:0"] = "spotiflac",
                ["MusicEnricher:DownloadProviders:1"] = "slskd",
                ["MusicEnricher:DownloadProviders:2"] = "yt-dlp",
                ["MusicEnricher:EnableWishlistDownloads"] = "false",
                ["StreamingFlac:Enabled"] = "false",
                ["StreamingFlac:SidecarUrl"] = "",
                ["Slskd:Enabled"] = "false",
                ["Slskd:BaseUrl"] = "",
                ["Slskd:ApiKey"] = "",
                ["Slskd:DownloadsDirectory"] = "",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddMusicHoarderServices();
        await using var sp = services.BuildServiceProvider();

        var descriptors = sp.GetServices<IProviderDescriptor>()
            .ToDictionary(d => d.Id, StringComparer.Ordinal);

        var pairs = new (string DownloadId, string UpgradeId)[]
        {
            (ProviderModuleIds.DownloadSpotiFlac, ProviderModuleIds.UpgradeSpotiFlac),
            (ProviderModuleIds.DownloadSlskd, ProviderModuleIds.UpgradeSlskd),
            (ProviderModuleIds.DownloadYtDlp, ProviderModuleIds.UpgradeYtDlp),
        };

        async Task AssertPairsMatchAsync(
            Dictionary<string, (int Priority, bool Enabled, bool Ready)> expectedByDownloadId)
        {
            foreach (var (downloadId, upgradeId) in pairs)
            {
                var download = descriptors[downloadId];
                var upgrade = descriptors[upgradeId];
                var expected = expectedByDownloadId[downloadId];

                Assert.Equal(ProviderCategory.Download, download.Category);
                Assert.Equal(ProviderCategory.QualityUpgrade, upgrade.Category);
                Assert.Equal(download.DisplayName, upgrade.DisplayName);
                Assert.True(download.SupportsOrdering);
                Assert.True(upgrade.SupportsOrdering);

                Assert.Equal(expected.Priority, download.GetDefaultPriority());
                Assert.Equal(download.GetDefaultPriority(), upgrade.GetDefaultPriority());

                Assert.Equal(expected.Enabled, download.GetDefaultEnabled());
                Assert.Equal(download.GetDefaultEnabled(), upgrade.GetDefaultEnabled());

                var downloadReadiness = await download.CheckReadinessAsync(CancellationToken.None);
                var upgradeReadiness = await upgrade.CheckReadinessAsync(CancellationToken.None);
                Assert.Equal(expected.Ready, downloadReadiness.IsReady);
                Assert.Equal(downloadReadiness, upgradeReadiness);
            }
        }

        // Initial options: spotiflac -> slskd -> yt-dlp, backends disabled and unconfigured.
        await AssertPairsMatchAsync(new()
        {
            [ProviderModuleIds.DownloadSpotiFlac] = (100, false, false),
            [ProviderModuleIds.DownloadSlskd] = (200, false, false),
            [ProviderModuleIds.DownloadYtDlp] = (300, true, false),
        });

        // Mutate live configuration: reverse order, drop slskd from chain, enable and configure backends.
        config["MusicEnricher:DownloadProviders:0"] = "yt-dlp";
        config["MusicEnricher:DownloadProviders:1"] = "spotiflac";
        config["MusicEnricher:DownloadProviders:2"] = "";
        config["MusicEnricher:EnableWishlistDownloads"] = "true";
        config["StreamingFlac:Enabled"] = "true";
        config["StreamingFlac:SidecarUrl"] = "http://localhost:8085";
        config["Slskd:Enabled"] = "true";
        config["Slskd:BaseUrl"] = "http://localhost:5030";
        config["Slskd:ApiKey"] = "test-key";
        config["Slskd:DownloadsDirectory"] = "/tmp/slskd-downloads";
        config.Reload();

        await AssertPairsMatchAsync(new()
        {
            [ProviderModuleIds.DownloadYtDlp] = (100, true, true),
            [ProviderModuleIds.DownloadSpotiFlac] = (200, true, true),
            [ProviderModuleIds.DownloadSlskd] = (1200, false, true),
        });
    }

    [Fact]
    public void EnvExample_LeavesAllInstanceSettingsUnpinnedAndDocumentsComposeVariables()
    {
        var repoRoot = FindRepoRoot();
        var envExample = File.ReadAllText(Path.Combine(repoRoot, ".env.example"));
        var selfHostingDoc = File.ReadAllText(Path.Combine(repoRoot, "docs", "SELF_HOSTING.md"));
        var dockerCompose = File.ReadAllText(Path.Combine(repoRoot, "docker-compose.yml"));

        var activeEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in envExample.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var sep = line.IndexOf('=');
            if (sep > 0)
                activeEnv[line[..sep].Trim()] = line[(sep + 1)..].Trim();
        }

        var operatorValues = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var def in InstanceSettingsCatalog.All)
        {
            Assert.False(
                activeEnv.ContainsKey(def.ComposeVariable),
                $".env.example must keep {def.ComposeVariable} commented out so copying it never pins {def.Key}.");
            operatorValues[def.Key] = def.ComposeBakedValues.Count > 0 ? def.ComposeBakedValues[0] : null;
        }

        var resolved = ResolvedSettings.Resolve(operatorValues, new Dictionary<string, string>());
        Assert.All(resolved.Settings, s => Assert.False(s.IsPinned, $"{s.Definition.Key} should remain editable."));

        var composeVars = Regex.Matches(dockerCompose, @"\$\{([A-Z0-9_]+)")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToList();

        foreach (var variable in composeVars)
        {
            Assert.True(
                envExample.Contains(variable, StringComparison.Ordinal),
                $"docker-compose.yml variable {variable} is missing from .env.example.");
            Assert.True(
                selfHostingDoc.Contains(variable, StringComparison.Ordinal),
                $"docker-compose.yml variable {variable} is missing from docs/SELF_HOSTING.md.");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "docker-compose.yml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root containing docker-compose.yml.");
    }

    // --- helpers ---

    private static MusicHoarderDbContext CreateDb(string dbName) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName).Options);

    private static ProviderRegistry CreateRegistry(string dbName, IEnumerable<IProviderDescriptor> descriptors) =>
        new(new DbNameScopeFactory(dbName), descriptors);

    private static ProviderModuleDescriptor Descriptor(
        string id,
        ProviderCategory category,
        string name,
        int priority,
        bool defaultEnabled,
        bool supportsOrdering = true) =>
        new(id, category, name, $"{name} description", () => priority, () => defaultEnabled, supportsOrdering);

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class DbNameScopeFactory(string dbName) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(CreateDb(dbName));

        private sealed class Scope(MusicHoarderDbContext db) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(db);
            public void Dispose() => db.Dispose();
        }

        private sealed class Provider(MusicHoarderDbContext db) : IServiceProvider
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(MusicHoarderDbContext) ? db : null;
        }
    }
}
