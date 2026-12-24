using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Providers;

namespace MusicHoarder.Api.Tests.Enrichment;

public sealed class LyricsLengthLimitTests
{
    private const int MaxLyricsCharacters = 131_072;

    [Fact]
    public async Task OversizedLyrics_AreRefusedAndRechecksPreserveStoredWords()
    {
        var options = await SeedSharedSongAsync();
        var oversized = new string('x', MaxLyricsCharacters + 1);
        await FetchLyricsAsync(options, new { id = 7, instrumental = false, plainLyrics = new string('y', 4_000_000) });

        var (stored, response) = await ReadBackAsync(options);
        Assert.Null(stored);
        Assert.True(response.Length <= MaxLyricsCharacters);

        await using var db = new MusicHoarderDbContext(options);
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        song.ApplyLyricsResult(oversized, oversized, instrumental: false);
        Assert.Null(song.SyncedLyrics);
        Assert.Null(song.PlainLyrics);
        Assert.Equal(LyricsStatus.NotFound, song.LyricsStatus);

        var plain = new string('p', MaxLyricsCharacters);
        song.ApplyLyricsResult(oversized, plain, instrumental: false, lrclibId: 7);
        Assert.Null(song.SyncedLyrics);
        Assert.Equal(plain, song.PlainLyrics);
        var changedAt = song.LyricsTextChangedAtUtc;

        Assert.False(song.TryApplyLyricsUpgrade(oversized, oversized, instrumental: false, lrclibId: 7));
        Assert.False(song.TryApplyLyricsUpgrade(oversized, null, instrumental: false, lrclibId: 8));
        Assert.Equal(plain, song.PlainLyrics);
        Assert.Null(song.SyncedLyrics);
        Assert.Equal("7", song.LrclibId);
        Assert.Equal(changedAt, song.LyricsTextChangedAtUtc);

        song.ApplyTranscriptionResult(oversized, oversized, model: "whisper-test");
        Assert.Null(song.TranscribedSyncedLyrics);
        Assert.Null(song.TranscribedPlainLyrics);
        song.ApplyTranscriptionResult(plain, plain, model: "whisper-test");
        Assert.Equal(plain, song.TranscribedSyncedLyrics);
        Assert.Equal(plain, song.TranscribedPlainLyrics);
    }

    private static async Task<DbContextOptions<MusicHoarderDbContext>> SeedSharedSongAsync()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using var db = new MusicHoarderDbContext(options);
        var song = NewSong();
        song.Id = 1;
        song.OwnerUserId = TestUsers.OwnerId;
        db.Songs.Add(song);
        db.SongShares.Add(new SongShare
        {
            Id = 1, OwnerUserId = TestUsers.OwnerId, SongId = 1, Scope = ShareScope.Song, Token = "tok",
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return options;
    }

    private static async Task FetchLyricsAsync(DbContextOptions<MusicHoarderDbContext> options, object reply)
    {
        using var http = new HttpClient(new Answer(JsonSerializer.Serialize(reply))) { BaseAddress = new Uri("https://lrclib.test/") };
        var lrcLib = new LrcLibService(http, NullLogger<LrcLibService>.Instance);
        var registry = new StaticProviderRegistry().Register(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, 100, true);
        await using var services = new ServiceCollection()
            .AddScoped(_ => new MusicHoarderDbContext(options))
            .BuildServiceProvider();
        var orchestrator = new EnrichmentOrchestrator(
            services.GetRequiredService<IServiceScopeFactory>(),
            [],
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" }),
            TestPipelineMetrics.Create(),
            NullLogger<EnrichmentOrchestrator>.Instance,
            registry,
            new LyricsFetcher([new LrcLibLyricsProvider(lrcLib)], registry));

        // Its answer says whether words were stored, which the callers read back from the row.
        await orchestrator.FetchLyricsForSongAsync(1);
    }

    private static async Task<(string? Stored, string Response)> ReadBackAsync(DbContextOptions<MusicHoarderDbContext> options)
    {
        // The accessor has no user: the visitor holds only the share link.
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(user: null));
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/share/tok/songs/1/lyrics";
        string? response = null;
        var middleware = new RequireAuthMiddleware(async _ =>
        {
            var result = await SharesEndpoints.GetSharedSongLyrics("tok", 1, db, CancellationToken.None);
            response = JsonSerializer.Serialize(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        });
        await middleware.InvokeAsync(context, new TestCurrentUserAccessor(user: null));
        Assert.NotNull(response);
        var stored = await db.Songs.IgnoreQueryFilters().Where(s => s.Id == 1).Select(s => s.PlainLyrics).SingleAsync();
        return (stored, response);
    }

    private sealed class Answer(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private static SongMetadata NewSong() => new()
    {
        SourcePath = "/music/source/test.mp3",
        FileSizeBytes = 1234,
        FileName = "test.mp3",
        Extension = ".mp3",
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = "Test Track",
        Artist = "Test Artist",
        EnrichmentStatus = EnrichmentStatus.Matched,
    };
}
