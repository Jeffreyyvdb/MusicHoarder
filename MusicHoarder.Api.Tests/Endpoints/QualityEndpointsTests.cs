using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Tests.Endpoints;

public class QualityEndpointsTests
{
    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    // The current (non-outdated) model used by the endpoints under test.
    private const string CurrentModel = "openai/gpt-4o-mini";

    private static IOptionsMonitor<QualityGradingOptions> Opts(string model = CurrentModel) =>
        new TestOptionsMonitor(new QualityGradingOptions { Model = model });

    private sealed class TestOptionsMonitor(QualityGradingOptions value) : IOptionsMonitor<QualityGradingOptions>
    {
        public QualityGradingOptions CurrentValue { get; } = value;
        public QualityGradingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<QualityGradingOptions, string?> listener) => null;
    }

    private static SongMetadata AddSong(
        MusicHoarderDbContext db, int n, EnrichmentStatus status, string directory = "/root/music")
    {
        var song = new SongMetadata
        {
            OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = $"{directory}/song{n}.mp3",
            FileName = $"song{n}.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1_000_000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = $"Song {n}",
            Artist = "Artist",
            EnrichmentStatus = status,
        };
        db.Songs.Add(song);
        db.SaveChanges();
        return song;
    }

    private static void AddGrade(
        MusicHoarderDbContext db, int songId, SongQualityVerdict verdict, int score, string statusAtGrade,
        int? promptVersion = null, string? model = CurrentModel, DateTime? at = null, string? issuesJson = null)
    {
        db.SongQualityGrades.Add(new SongQualityGrade
        {
            SongId = songId,
            OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
            Score = score,
            Verdict = verdict,
            EnrichmentStatusAtGrade = statusAtGrade,
            PromptVersion = promptVersion ?? QualityGradingPrompt.Version,
            Model = model,
            IssuesJson = issuesJson,
            GradedAtUtc = at ?? DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private static T Read<T>(object result, string prop)
    {
        var value = ((IValueHttpResult)result).Value!;
        return (T)value.GetType().GetProperty(prop, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)!.GetValue(value)!;
    }

    private static T Prop<T>(object row, string prop) =>
        (T)row.GetType().GetProperty(prop, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)!.GetValue(row)!;

    // Grades songs n..n+count-1 with one verdict, scores stepping from `score`; returns the next free n.
    private static int AddGraded(
        MusicHoarderDbContext db, int n, int count, SongQualityVerdict verdict, int score, int scoreStep = 0,
        string directory = "/root/music")
    {
        for (var i = 0; i < count; i++)
        {
            var song = AddSong(db, n + i, EnrichmentStatus.Matched, directory);
            AddGrade(db, song.Id, verdict, score + i * scoreStep, "Matched");
        }
        return n + count;
    }

    [Fact]
    public async Task GetSongs_WithoutPagingParams_Returns200()
    {
        // Regression: skip/take are optional. A non-nullable int query param is treated as
        // *required* by minimal API and 400s when absent — defaults must keep the route callable.
        using var db = NewContext();

        var result = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(0, Read<int>(result, "total"));
    }

    [Fact]
    public async Task GetSongs_FiltersByBucketCategory()
    {
        using var db = NewContext();
        var silent = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, silent.Id, SongQualityVerdict.Wrong, 20, "Matched");        // silent failure
        var verified = AddSong(db, 2, EnrichmentStatus.Matched);
        AddGrade(db, verified.Id, SongQualityVerdict.Excellent, 95, "Matched");  // verified clean

        Assert.Equal(2, Read<int>(await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None), "total"));
        Assert.Equal(1, Read<int>(await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "silent"), "total"));
        Assert.Equal(1, Read<int>(await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "verified"), "total"));
        Assert.Equal(0, Read<int>(await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "flagged"), "total"));
    }

    [Fact]
    public async Task GetSongs_FlagsGradesFromAnOlderPromptVersionOrModelAsOutdated()
    {
        using var db = NewContext();
        var current = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, current.Id, SongQualityVerdict.Good, 80, "Matched"); // current prompt + model
        var oldPrompt = AddSong(db, 2, EnrichmentStatus.Matched);
        AddGrade(db, oldPrompt.Id, SongQualityVerdict.Good, 80, "Matched", promptVersion: 1);
        var oldModel = AddSong(db, 3, EnrichmentStatus.Matched);
        AddGrade(db, oldModel.Id, SongQualityVerdict.Good, 80, "Matched", model: "some/older-model");

        var items = Read<List<object>>(
            await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, take: 500), "items");

        bool Outdated(object row) => Prop<bool>(row, "isOutdated");
        int IdOf(object row) => Prop<int>(row, "songId");
        var byId = items.ToDictionary(IdOf, Outdated);

        Assert.False(byId[current.Id]);
        Assert.True(byId[oldPrompt.Id]);
        Assert.True(byId[oldModel.Id]);
    }

    [Fact]
    public async Task GetSongs_UsesOnlyTheLatestGradePerSong()
    {
        using var db = NewContext();
        var song = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, song.Id, SongQualityVerdict.Wrong, 20, "Matched",
            at: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        AddGrade(db, song.Id, SongQualityVerdict.Good, 80, "Matched",
            at: new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

        var result = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None);

        // The superseded Wrong grade must not surface as a second row.
        Assert.Equal(1, Read<int>(result, "total"));
        var row = Read<List<object>>(result, "items").Single();
        Assert.Equal("Good", Prop<string>(row, "verdict"));
    }

    [Fact]
    public async Task GetSongs_ParsesStoredIssueJson_AndTreatsGarbageAsNoIssues()
    {
        using var db = NewContext();
        var graded = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, graded.Id, SongQualityVerdict.Wrong, 20, "Matched",
            issuesJson: """[{"code":"unsupported_identity","severity":"high"},{"code":"low_confidence","severity":"medium"}]""");
        var garbage = AddSong(db, 2, EnrichmentStatus.Matched);
        AddGrade(db, garbage.Id, SongQualityVerdict.Good, 80, "Matched", issuesJson: "not-json");

        var items = Read<List<object>>(
            await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None), "items");

        int IdOf(object row) => Prop<int>(row, "songId");
        List<GradingIssue> IssuesOf(object row) => Prop<List<GradingIssue>>(row, "issues");
        var byId = items.ToDictionary(IdOf, IssuesOf);

        Assert.Equal(["unsupported_identity", "low_confidence"], byId[graded.Id].Select(i => i.Code));
        Assert.Empty(byId[garbage.Id]);
    }

    [Fact]
    public async Task GetOverview_CountsOutdatedGrades()
    {
        using var db = NewContext();
        var current = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, current.Id, SongQualityVerdict.Good, 80, "Matched");
        var stale = AddSong(db, 2, EnrichmentStatus.Matched);
        AddGrade(db, stale.Id, SongQualityVerdict.Good, 80, "Matched", promptVersion: 1);

        var result = await QualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);

        Assert.Equal(1, Read<int>(result, "outdatedCount"));
    }

    [Fact]
    public async Task GetOverview_RanksWrongThenQuestionableFirst_EvenBehindManyUngradeable()
    {
        // Regression: Ungradeable is 0 in the enum, so ordering by the number filled all 50
        // worst-offender slots with it and the Inbox's AI-flagged queue read 0.
        using var db = NewContext();
        var n = AddGraded(db, 1, 60, SongQualityVerdict.Ungradeable, 0);
        n = AddGraded(db, n, 3, SongQualityVerdict.Wrong, 30, scoreStep: -10);        // 30, 20, 10
        n = AddGraded(db, n, 2, SongQualityVerdict.Questionable, 50, scoreStep: -5);  // 50, 45
        AddGraded(db, n, 5, SongQualityVerdict.Good, 80);

        var result = await QualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);

        var worst = Read<List<object>>(result, "worstOffenders");
        Assert.Equal(50, worst.Count);
        Assert.Equal(
            ["Wrong", "Wrong", "Wrong", "Questionable", "Questionable", "Good", "Good", "Good", "Good", "Good"],
            worst.Take(10).Select(r => Prop<string>(r, "verdict")));
        Assert.Equal([10, 20, 30, 45, 50], worst.Take(5).Select(r => Prop<int>(r, "score")));
        Assert.All(worst.Skip(10), r => Assert.Equal("Ungradeable", Prop<string>(r, "verdict")));
        Assert.Equal(5, Read<int>(result, "aiFlaggedCount"));
    }

    [Fact]
    public async Task GetSongs_WrongOrQuestionable_ListsTheWholeQueue_WorstFirst()
    {
        using var db = NewContext();
        var n = AddGraded(db, 1, 60, SongQualityVerdict.Ungradeable, 0);
        n = AddGraded(db, n, 30, SongQualityVerdict.Questionable, 69, scoreStep: -1);
        n = AddGraded(db, n, 40, SongQualityVerdict.Wrong, 39, scoreStep: -1);
        AddGraded(db, n, 10, SongQualityVerdict.Excellent, 95);

        var result = await QualityEndpoints.GetSongs(
            db, Opts(), CancellationToken.None, category: "wrong-or-questionable");

        // All 70 — not capped at the overview's 50 — and the same figure the overview reports.
        Assert.Equal(70, Read<int>(result, "total"));
        var items = Read<List<object>>(result, "items");
        Assert.Equal(70, items.Count);
        Assert.All(items.Take(40), r => Assert.Equal("Wrong", Prop<string>(r, "verdict")));
        Assert.All(items.Skip(40), r => Assert.Equal("Questionable", Prop<string>(r, "verdict")));
        var scores = items.Select(r => Prop<int>(r, "score")).ToList();
        Assert.Equal(scores.Take(40).Order(), scores.Take(40));
        Assert.Equal(scores.Skip(40).Order(), scores.Skip(40));
        Assert.Equal(70, Read<int>(await QualityEndpoints.GetOverview(db, Opts(), CancellationToken.None), "aiFlaggedCount"));

        // Paged: the second page carries the remainder under the same total.
        var page2 = await QualityEndpoints.GetSongs(
            db, Opts(), CancellationToken.None, category: "wrong-or-questionable", skip: 50, take: 50);
        Assert.Equal(70, Read<int>(page2, "total"));
        Assert.Equal(20, Read<List<object>>(page2, "items").Count);
    }

    [Fact]
    public async Task GetSongs_All_PutsUngradeableLast()
    {
        using var db = NewContext();
        var n = AddGraded(db, 1, 1, SongQualityVerdict.Ungradeable, 0);
        n = AddGraded(db, n, 1, SongQualityVerdict.Excellent, 95);
        n = AddGraded(db, n, 1, SongQualityVerdict.Wrong, 20);
        AddGraded(db, n, 1, SongQualityVerdict.Questionable, 55);

        var items = Read<List<object>>(await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None), "items");

        Assert.Equal(["Wrong", "Questionable", "Excellent", "Ungradeable"], items.Select(r => Prop<string>(r, "verdict")));
    }

    [Fact]
    public async Task GetOverview_DirectoryWorstVerdict_IsUngradeableOnlyWhenNothingWasJudged()
    {
        using var db = NewContext();
        var n = AddGraded(db, 1, 1, SongQualityVerdict.Ungradeable, 0, directory: "/music/mixed");
        n = AddGraded(db, n, 1, SongQualityVerdict.Wrong, 20, directory: "/music/mixed");
        n = AddGraded(db, n, 1, SongQualityVerdict.Excellent, 95, directory: "/music/mixed");
        n = AddGraded(db, n, 1, SongQualityVerdict.Ungradeable, 0, directory: "/music/good");
        n = AddGraded(db, n, 1, SongQualityVerdict.Good, 80, directory: "/music/good");
        AddGraded(db, n, 2, SongQualityVerdict.Ungradeable, 0, directory: "/music/unjudged");

        var directories = Read<List<object>>(
            await QualityEndpoints.GetOverview(db, Opts(), CancellationToken.None), "directories");
        var worstByDir = directories.ToDictionary(d => Prop<string>(d, "directory"), d => Prop<string>(d, "worstVerdict"));

        Assert.Equal("Wrong", worstByDir["/music/mixed"]);
        Assert.Equal("Good", worstByDir["/music/good"]);
        Assert.Equal("Ungradeable", worstByDir["/music/unjudged"]);
    }

    [Fact]
    public async Task GetOverview_HandlesTiedGradedAtUtcWithoutThrowing()
    {
        using var db = NewContext();
        var song = AddSong(db, 1, EnrichmentStatus.Matched);
        var tiedTime = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        AddGrade(db, song.Id, SongQualityVerdict.Wrong, 15, "Matched", at: tiedTime);
        AddGrade(db, song.Id, SongQualityVerdict.Wrong, 25, "Matched", at: tiedTime);

        var result = await QualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        var worst = Read<List<object>>(result, "worstOffenders");
        Assert.Equal(2, worst.Count);
    }
    // Grading is the library owner's to pay for: a manual enqueue counts and queues only their songs,
    // so the count it reports is what the worker will grade.
    [Fact]
    public async Task Manual_enqueues_count_and_queue_only_the_library_owners_songs()
    {
        using var db = NewContext();
        var owners = AddSong(db, 1, EnrichmentStatus.Matched);
        var others = AddSong(db, 2, EnrichmentStatus.Matched);
        others.OwnerUserId = Guid.NewGuid();
        db.SaveChanges();
        AddGrade(db, owners.Id, SongQualityVerdict.Good, 80, "Matched", model: "old/model");
        AddGrade(db, others.Id, SongQualityVerdict.Good, 80, "Matched", model: "old/model");
        var opts = ConfiguredOpts();
        var settings = new GradingOnSettings();

        foreach (var enqueue in new Func<QualityGradingChannel, Task<IResult>>[]
                 {
                     channel => QualityEndpoints.GradeAll(db, channel, opts, settings, CancellationToken.None),
                     channel => QualityEndpoints.GradeOutdated(db, channel, opts, settings, CancellationToken.None),
                     channel => QualityEndpoints.GradeDirectory(
                         new QualityEndpoints.GradeDirectoryRequest("/root/music"), db, channel, opts, settings, CancellationToken.None),
                 })
        {
            var channel = new QualityGradingChannel(new QualityGradingProgressTracker());

            var result = await enqueue(channel);

            Assert.Equal(1, Read<int>(result, "enqueued"));
            Assert.True(channel.Reader.TryRead(out var item));
            Assert.Equal(owners.Id, item.SongId);
            Assert.False(channel.Reader.TryRead(out _));
        }
    }

    [Fact]
    public async Task Grading_one_song_of_another_account_is_not_found()
    {
        using var db = NewContext();
        var song = AddSong(db, 1, EnrichmentStatus.Matched);
        song.OwnerUserId = Guid.NewGuid();
        db.SaveChanges();

        var result = await QualityEndpoints.GradeSong(
            song.Id, db, new NeverGrades(), ConfiguredOpts(), new GradingOnSettings(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task Dismiss_AndUndismiss_TogglesWrongOrQuestionableAndAiFlaggedCount()
    {
        using var db = NewContext();
        var wrong = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, wrong.Id, SongQualityVerdict.Wrong, 25, "Matched",
            at: new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        var questionable = AddSong(db, 2, EnrichmentStatus.Matched);
        AddGrade(db, questionable.Id, SongQualityVerdict.Questionable, 55, "Matched",
            at: new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));

        var dismissResult = await QualityEndpoints.DismissSongGrade(wrong.Id, db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)dismissResult).StatusCode);
        Assert.NotNull(Read<DateTime?>(dismissResult, "dismissedAtUtc"));

        // Excluded from wrong-or-questionable and aiFlaggedCount, but grade history stays intact in "all".
        Assert.Equal(1, Read<int>(await QualityEndpoints.GetSongs(
            db, Opts(), CancellationToken.None, category: "wrong-or-questionable"), "total"));
        Assert.Equal(1, Read<int>(await QualityEndpoints.GetOverview(
            db, Opts(), CancellationToken.None), "aiFlaggedCount"));
        Assert.Equal(2, Read<int>(await QualityEndpoints.GetSongs(
            db, Opts(), CancellationToken.None, category: "all"), "total"));

        // Undismiss restores the track to both wrong-or-questionable and aiFlaggedCount.
        var undismissResult = await QualityEndpoints.UndismissSongGrade(wrong.Id, db, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)undismissResult).StatusCode);
        Assert.Equal(2, Read<int>(await QualityEndpoints.GetSongs(
            db, Opts(), CancellationToken.None, category: "wrong-or-questionable"), "total"));
        Assert.Equal(2, Read<int>(await QualityEndpoints.GetOverview(
            db, Opts(), CancellationToken.None), "aiFlaggedCount"));
    }

    [Fact]
    public async Task Dismissed_Grade_Resurfaces_WhenNewerRegradeIsInserted()
    {
        using var db = NewContext();
        var song = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, song.Id, SongQualityVerdict.Questionable, 50, "Matched",
            at: new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));

        await QualityEndpoints.DismissSongGrade(song.Id, db, CancellationToken.None);
        Assert.Equal(0, Read<int>(await QualityEndpoints.GetSongs(
            db, Opts(), CancellationToken.None, category: "wrong-or-questionable"), "total"));

        // A future AI re-grade inserts a new row with DismissedAtUtc = null, so regressions resurface.
        AddGrade(db, song.Id, SongQualityVerdict.Wrong, 20, "Matched",
            at: new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(1, Read<int>(await QualityEndpoints.GetSongs(
            db, Opts(), CancellationToken.None, category: "wrong-or-questionable"), "total"));
        Assert.Equal(1, Read<int>(await QualityEndpoints.GetOverview(
            db, Opts(), CancellationToken.None), "aiFlaggedCount"));
    }

    [Fact]
    public async Task Dismiss_UngradedOrMissingSong_IsNotFound()
    {
        using var db = NewContext();
        var ungraded = AddSong(db, 1, EnrichmentStatus.Matched);

        var r1 = await QualityEndpoints.DismissSongGrade(ungraded.Id, db, CancellationToken.None);
        var r2 = await QualityEndpoints.UndismissSongGrade(9999, db, CancellationToken.None);

        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)r1).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)r2).StatusCode);
    }

    [Fact]
    public async Task GetProgress_WhenEnabled_ReportsConfiguredEnabledAndLastError()
    {
        var tracker = new QualityGradingProgressTracker();
        tracker.RecordError("rate_limit", "429 Too Many Requests");
        var runId = Guid.NewGuid();
        tracker.StartCycle(runId, total: 10);
        tracker.IncrementGraded();
        tracker.RecordError("provider_error", "Transient failure");

        var result = await QualityEndpoints.GetProgress(
            tracker, ConfiguredOpts(), new GradingSettings(enabled: true), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.True(Read<bool>(result, "active"));
        Assert.True(Read<bool>(result, "aiGradingConfigured"));
        Assert.True(Read<bool>(result, "aiGradingEnabled"));
        Assert.Equal(runId, Read<Guid>(result, "runId"));
        Assert.Equal(10, Read<int>(result, "total"));
        Assert.Equal(1, Read<int>(result, "processed"));
        var lastError = Read<object?>(result, "lastError");
        Assert.NotNull(lastError);
        Assert.Equal("provider_error", Prop<string>(lastError, "code"));
        Assert.Equal("Transient failure", Prop<string>(lastError, "message"));
    }

    [Fact]
    public async Task GetProgress_WhenDisabled_ReportsConfiguredSeparatelyAndSuppressesLastError()
    {
        var tracker = new QualityGradingProgressTracker();
        tracker.RecordError("rate_limit", "429 Too Many Requests");

        var result = await QualityEndpoints.GetProgress(
            tracker, ConfiguredOpts(), new GradingSettings(enabled: false), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.False(Read<bool>(result, "active"));
        Assert.True(Read<bool>(result, "aiGradingConfigured"));
        Assert.False(Read<bool>(result, "aiGradingEnabled"));
        Assert.Null(Read<object?>(result, "lastError"));
    }

    [Fact]
    public async Task WorstOffenderAndSongRow_SerializeWithExpectedCamelCaseJsonKeys()
    {
        using var db = NewContext();
        var song = AddSong(db, 1, EnrichmentStatus.Matched);
        AddGrade(db, song.Id, SongQualityVerdict.Wrong, 25, "Matched");

        var overview = await QualityEndpoints.GetOverview(db, Opts(), CancellationToken.None);
        var songs = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None);

        var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var worstEl = JsonSerializer.SerializeToElement(Read<List<object>>(overview, "worstOffenders").Single(), webJson);
        var rowEl = JsonSerializer.SerializeToElement(Read<List<object>>(songs, "items").Single(), webJson);

        string[] sharedKeys =
        [
            "songId", "fileName", "sourcePath", "artist", "title", "album", "score", "verdict",
            "summary", "issues", "enrichmentStatusAtGrade", "destinationPathPreview", "gradedAtUtc",
        ];
        foreach (var key in sharedKeys)
        {
            Assert.True(worstEl.TryGetProperty(key, out _), $"worstOffender missing '{key}'");
            Assert.True(rowEl.TryGetProperty(key, out _), $"songRow missing '{key}'");
        }

        Assert.False(worstEl.TryGetProperty("bucket", out _));
        Assert.True(rowEl.TryGetProperty("dismissedAtUtc", out _));
        Assert.True(rowEl.TryGetProperty("bucket", out _));
        Assert.True(rowEl.TryGetProperty("isOutdated", out _));
    }

    private static IOptionsMonitor<QualityGradingOptions> ConfiguredOpts() =>
        new TestOptionsMonitor(new QualityGradingOptions
        {
            Enabled = true, ApiKey = "key", BaseUrl = "https://grader.invalid", Model = CurrentModel,
        });

    private sealed class GradingOnSettings() : GradingSettings(enabled: true);

    private class GradingSettings(bool enabled) : IRuntimeSettingsService
    {
        private readonly EffectiveSettings _settings = new(
            true, true, true, true, true, true,
            QualityGradingEnabled: enabled, AutoDownloadWishlist: false, AlbumCompletionEnabled: false,
            ReleaseStagedSourcesEnabled: false, UpdatedAtUtc: null);

        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(_settings);
        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) => Task.FromResult(_settings);
    }

    private sealed class NeverGrades : IQualityGradingService
    {
        public Task<GradeSongResult> GradeSongAsync(int songId, bool force = false, CancellationToken ct = default) =>
            throw new InvalidOperationException("graded a song that is not the library owner's");
    }
}
