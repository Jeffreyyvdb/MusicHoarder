using System.Collections;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Tests.Endpoints;

public class AlbumQualityEndpointsTests
{
    private const string CurrentModel = "openai/gpt-4o-mini";

    private static IOptionsMonitor<QualityGradingOptions> Opts(string model = CurrentModel) =>
        new TestOptionsMonitor(new QualityGradingOptions { Model = model });

    private sealed class TestOptionsMonitor(QualityGradingOptions value) : IOptionsMonitor<QualityGradingOptions>
    {
        public QualityGradingOptions CurrentValue { get; } = value;
        public QualityGradingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<QualityGradingOptions, string?> listener) => null;
    }

    [Fact]
    public async Task GetOverview_RollsUpVerdicts_AndOrdersWorstFirst()
    {
        await using var db = NewContext();
        db.CanonicalAlbums.Add(Album(1, "Discovery", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbums.Add(Album(2, "Homework", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbums.Add(Album(3, "Alive", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbumQualityGrades.Add(Grade(1, SongQualityVerdict.Wrong, 20));
        db.CanonicalAlbumQualityGrades.Add(Grade(2, SongQualityVerdict.Excellent, 95));
        // Gradeable means owned: the third canonical album has no tracks in the library.
        db.Songs.Add(OwnedSong(1, "Discovery"));
        db.Songs.Add(OwnedSong(2, "Homework"));
        await db.SaveChangesAsync();

        var result = await AlbumQualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);

        var value = Value(result);
        Assert.Equal(2, GetProperty<int>(value, "gradeableTotal"));
        Assert.Equal(1, GetProperty<int>(value, "wrongCount"));

        var worst = ((IEnumerable)GetProperty<object>(value, "worstOffenders")!).Cast<object>().ToList();
        Assert.Equal(2, worst.Count);
        // Wrong (worst) first.
        Assert.Equal("Wrong", GetProperty<string>(worst[0], "verdict"));
    }

    [Fact]
    public async Task GetOverview_NamesTheAlbumAsTheOwnedSongsDo()
    {
        await using var db = NewContext();
        var album = Album(1, "discovery", CanonicalAlbumStatus.Fetched);
        album.DisplayTitle = "Discovery (Deluxe Edition)";
        db.CanonicalAlbums.Add(album);
        db.CanonicalAlbumQualityGrades.Add(Grade(1, SongQualityVerdict.Wrong, 20));
        db.Songs.Add(OwnedSong(1, "Discovery"));
        await db.SaveChangesAsync();

        var value = Value(await AlbumQualityEndpoints.GetOverview(db, Opts(), CancellationToken.None));

        var row = Assert.Single(((IEnumerable)GetProperty<object>(value, "worstOffenders")!).Cast<object>());
        Assert.Equal("Discovery (Deluxe Edition)", GetProperty<string>(row, "album"));
        Assert.Equal("artist1", GetProperty<string>(row, "ownedArtist"));
        Assert.Equal("Discovery", GetProperty<string>(row, "ownedAlbum"));
    }

    [Fact]
    public async Task GetOverview_PutsUngradeableAlbumsLast()
    {
        // Ungradeable is 0 in the enum; ordering by the number used to rank it above Wrong.
        await using var db = NewContext();
        db.CanonicalAlbums.Add(Album(1, "Discovery", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbums.Add(Album(2, "Homework", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbums.Add(Album(3, "Alive", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbums.Add(Album(4, "Human After All", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbumQualityGrades.Add(Grade(1, SongQualityVerdict.Ungradeable, 0));
        db.CanonicalAlbumQualityGrades.Add(Grade(2, SongQualityVerdict.Excellent, 95));
        db.CanonicalAlbumQualityGrades.Add(Grade(3, SongQualityVerdict.Questionable, 50));
        db.CanonicalAlbumQualityGrades.Add(Grade(4, SongQualityVerdict.Wrong, 20));
        await db.SaveChangesAsync();

        var result = await AlbumQualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);

        var worst = ((IEnumerable)GetProperty<object>(Value(result), "worstOffenders")!).Cast<object>().ToList();
        Assert.Equal(
            ["Wrong", "Questionable", "Excellent", "Ungradeable"],
            worst.Select(w => GetProperty<string>(w, "verdict")));
    }

    [Fact]
    public async Task GetOverview_UsesLatestGradePerAlbum()
    {
        await using var db = NewContext();
        db.CanonicalAlbums.Add(Album(1, "Discovery", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbumQualityGrades.Add(Grade(1, SongQualityVerdict.Wrong, 20, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        db.CanonicalAlbumQualityGrades.Add(Grade(1, SongQualityVerdict.Good, 80, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)));
        await db.SaveChangesAsync();

        var result = await AlbumQualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);

        var value = Value(result);
        // Only the latest grade (Good) counts — not both.
        var library = GetProperty<object>(value, "library");
        var verdicts = GetProperty<object>(library, "verdicts");
        Assert.Equal(1, GetProperty<int>(verdicts, "good"));
        Assert.Equal(0, GetProperty<int>(verdicts, "wrong"));
    }

    [Fact]
    public async Task GetOverview_CountsOutdatedGrades()
    {
        await using var db = NewContext();
        db.CanonicalAlbums.Add(Album(1, "Discovery", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbums.Add(Album(2, "Homework", CanonicalAlbumStatus.Fetched));
        db.CanonicalAlbumQualityGrades.Add(Grade(1, SongQualityVerdict.Good, 80));                    // current model
        db.CanonicalAlbumQualityGrades.Add(Grade(2, SongQualityVerdict.Good, 80, model: "old/model")); // outdated
        await db.SaveChangesAsync();

        var result = await AlbumQualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);
        Assert.Equal(1, GetProperty<int>(Value(result), "outdatedCount"));
    }

    [Fact]
    public async Task GetProgress_WhenEnabled_ReportsConfiguredEnabledAndLastError()
    {
        var tracker = new AlbumGradingProgressTracker();
        var runId = Guid.NewGuid();
        tracker.StartCycle(runId, total: 5);
        tracker.IncrementFailed();
        tracker.RecordError("rate_limit", "429 Too Many Requests");

        var result = await AlbumQualityEndpoints.GetProgress(
            tracker, ConfiguredOpts(), new GradingSettings(enabled: true), CancellationToken.None);

        var value = Value(result);
        Assert.True(GetProperty<bool>(value, "active"));
        Assert.True(GetProperty<bool>(value, "aiGradingConfigured"));
        Assert.True(GetProperty<bool>(value, "aiGradingEnabled"));
        Assert.Equal(runId, GetProperty<Guid>(value, "runId"));
        Assert.Equal(5, GetProperty<int>(value, "total"));
        Assert.Equal(1, GetProperty<int>(value, "processed"));
        var lastError = GetProperty<object?>(value, "lastError");
        Assert.NotNull(lastError);
        Assert.Equal("rate_limit", GetProperty<string>(lastError, "code"));
        Assert.Equal("429 Too Many Requests", GetProperty<string>(lastError, "message"));
    }

    [Fact]
    public async Task GetProgress_WhenDisabled_ReportsConfiguredSeparatelyAndSuppressesLastError()
    {
        var tracker = new AlbumGradingProgressTracker();
        tracker.RecordError("rate_limit", "429 Too Many Requests");

        var result = await AlbumQualityEndpoints.GetProgress(
            tracker, ConfiguredOpts(), new GradingSettings(enabled: false), CancellationToken.None);

        var value = Value(result);
        Assert.False(GetProperty<bool>(value, "active"));
        Assert.True(GetProperty<bool>(value, "aiGradingConfigured"));
        Assert.False(GetProperty<bool>(value, "aiGradingEnabled"));
        Assert.Null(GetProperty<object?>(value, "lastError"));
    }

    private static IOptionsMonitor<QualityGradingOptions> ConfiguredOpts() =>
        new TestOptionsMonitor(new QualityGradingOptions
        {
            Enabled = true, ApiKey = "key", BaseUrl = "https://grader.invalid", Model = CurrentModel,
        });

    private sealed class GradingSettings(bool enabled) : IRuntimeSettingsService
    {
        private readonly EffectiveSettings _settings = new(
            true, true, true, true, true, true,
            QualityGradingEnabled: enabled, AutoDownloadWishlist: false, AlbumCompletionEnabled: false,
            ReleaseStagedSourcesEnabled: false, UpdatedAtUtc: null);

        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(_settings);
        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) => Task.FromResult(_settings);
    }

    private static object Value(IResult result) => result.GetType().GetProperty("Value")!.GetValue(result)!;

    private static T GetProperty<T>(object obj, string name)
    {
        var prop = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException($"Property '{name}' not found on {obj.GetType()}");
        return (T)prop.GetValue(obj)!;
    }

    private static CanonicalAlbum Album(int id, string title, CanonicalAlbumStatus status) => new()
    {
        Id = id,
        ArtistKey = $"artist{id}",
        AlbumKey = title.ToLowerInvariant(),
        DisplayArtist = $"Artist {id}",
        DisplayTitle = title,
        Status = status,
    };

    /// <summary>A matched track of <see cref="Album"/>'s album: its keys normalize to the album's.</summary>
    private static SongMetadata OwnedSong(int albumId, string title) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/src/{albumId}/1.flac",
        FileName = "1.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        AlbumArtist = $"artist{albumId}",
        Album = title,
        EnrichmentStatus = EnrichmentStatus.Matched,
    };

    private static CanonicalAlbumQualityGrade Grade(
        int albumId, SongQualityVerdict verdict, int score, DateTime? at = null,
        int? promptVersion = null, string? model = CurrentModel) => new()
        {
            CanonicalAlbumId = albumId,
            OwnerUserId = WellKnownUsers.OwnerId,
            Verdict = verdict,
            Score = score,
            PromptVersion = promptVersion ?? AlbumGradingPrompt.Version,
            Model = model,
            GradedAtUtc = at ?? DateTime.UtcNow,
        };

    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
