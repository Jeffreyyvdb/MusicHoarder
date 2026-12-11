using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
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
    public async Task ExportSong_ReturnsDossierAndGrade_AndLeavesChangeTrackerEmpty()
    {
        var dbName = Guid.NewGuid().ToString("N");
        int gradedId, ungradedId, deletedId;
        var tiedTime = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        using (var seed = NewContext(dbName))
        {
            var graded = AddSong(seed, 1, EnrichmentStatus.Matched);
            seed.SongProviderAttempts.Add(new SongProviderAttempt
            {
                SongId = graded.Id,
                Provider = EnrichmentProvider.SpotifyAPI,
                Status = ProviderAttemptStatus.Matched,
                AttemptedAtUtc = tiedTime,
            });
            seed.SongMetadataChanges.Add(new SongMetadataChange
            {
                SongId = graded.Id,
                FieldName = "Title",
                OldValue = "Old",
                NewValue = "Song 1",
                Source = "SpotifyAPI",
                Confidence = 0.95,
                CreatedAtUtc = tiedTime,
                AppliedAtUtc = tiedTime,
            });
            seed.SaveChanges();
            AddGrade(seed, graded.Id, SongQualityVerdict.Questionable, 55, "Matched", at: tiedTime);
            AddGrade(seed, graded.Id, SongQualityVerdict.Excellent, 95, "Matched", at: tiedTime);
            gradedId = graded.Id;

            var ungraded = AddSong(seed, 2, EnrichmentStatus.Matched);
            ungradedId = ungraded.Id;

            var deleted = AddSong(seed, 3, EnrichmentStatus.Matched);
            deleted.DeletedAtUtc = DateTime.UtcNow;
            seed.SaveChanges();
            deletedId = deleted.Id;
        }

        var factory = DossierFactory();
        using var db = NewContext(dbName);

        var notFoundMissing = await QualityEndpoints.ExportSong(99999, db, factory, CancellationToken.None);
        var notFoundDeleted = await QualityEndpoints.ExportSong(deletedId, db, factory, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)notFoundMissing).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)notFoundDeleted).StatusCode);

        var gradedResult = await QualityEndpoints.ExportSong(gradedId, db, factory, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)gradedResult).StatusCode);
        var gradedDossier = Read<SongGradingDossier>(gradedResult, "dossier");
        var gradedExport = Read<object>(gradedResult, "grade");
        Assert.Equal(gradedId, gradedDossier.SongId);
        Assert.Single(gradedDossier.ProviderAttempts);
        Assert.Single(gradedDossier.ChangeLog);
        Assert.Equal("Excellent", Prop<string>(gradedExport, "verdict"));
        Assert.Equal(95, Prop<int>(gradedExport, "score"));

        var ungradedResult = await QualityEndpoints.ExportSong(ungradedId, db, factory, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)ungradedResult).StatusCode);
        var ungradedValue = ((IValueHttpResult)ungradedResult).Value!;
        Assert.Null(ungradedValue.GetType().GetProperty("grade")!.GetValue(ungradedValue));

        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ExportDirectory_ReturnsOrderedDossiersWithAttemptsChangesAndLatestGrade_AndLeavesChangeTrackerEmpty()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var tiedTime = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var earlierTime = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        using (var seed = NewContext(dbName))
        {
            // Insert out of SourcePath order to verify explicit SourcePath sorting.
            var songC = AddSongWithPath(seed, "/root/target/c.mp3", "Song C");
            var songA = AddSongWithPath(seed, "/root/target/a.mp3", "Song A");
            var songB = AddSongWithPath(seed, "/root/target/b.mp3", "Song B");
            var deleted = AddSongWithPath(seed, "/root/target/d_deleted.mp3", "Deleted");
            deleted.DeletedAtUtc = DateTime.UtcNow;
            var otherDir = AddSongWithPath(seed, "/root/other/x.mp3", "Other");
            seed.SaveChanges();

            seed.SongProviderAttempts.Add(new SongProviderAttempt
            {
                SongId = songA.Id,
                Provider = EnrichmentProvider.AcoustID,
                Status = ProviderAttemptStatus.Matched,
                AttemptedAtUtc = earlierTime,
            });
            seed.SongMetadataChanges.Add(new SongMetadataChange
            {
                SongId = songA.Id,
                FieldName = "Artist",
                OldValue = "Old Artist",
                NewValue = "Artist",
                Source = "AcoustID",
                Confidence = 0.9,
                CreatedAtUtc = earlierTime,
                AppliedAtUtc = earlierTime,
            });
            seed.SaveChanges();

            // Song A: older grade + two newer grades tied on GradedAtUtc (higher Id must win).
            AddGrade(seed, songA.Id, SongQualityVerdict.Wrong, 10, "Matched", at: earlierTime);
            AddGrade(seed, songA.Id, SongQualityVerdict.Questionable, 50, "Matched", at: tiedTime);
            AddGrade(seed, songA.Id, SongQualityVerdict.Good, 88, "Matched", at: tiedTime);

            // Song B: ungraded (grade must be null).
            // Song C: single grade.
            AddGrade(seed, songC.Id, SongQualityVerdict.Excellent, 97, "Matched", at: earlierTime);
            AddGrade(seed, otherDir.Id, SongQualityVerdict.Wrong, 5, "Matched", at: earlierTime);
        }

        var factory = DossierFactory();
        using var db = NewContext(dbName);

        var badRequest = await QualityEndpoints.ExportDirectory("   ", db, factory, CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)badRequest).StatusCode);

        var result = await QualityEndpoints.ExportDirectory("/root/target", db, factory, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal("directory", Read<string>(result, "scope"));
        Assert.Equal("/root/target", Read<string>(result, "path"));
        Assert.Equal(3, Read<int>(result, "count"));

        var items = Read<List<object>>(result, "items");
        Assert.Equal(
            ["/root/target/a.mp3", "/root/target/b.mp3", "/root/target/c.mp3"],
            items.Select(i => Prop<SongGradingDossier>(i, "dossier").File.SourcePath));

        var dossierA = Prop<SongGradingDossier>(items[0], "dossier");
        Assert.Single(dossierA.ProviderAttempts);
        Assert.Single(dossierA.ChangeLog);
        var gradeA = Prop<object>(items[0], "grade");
        Assert.Equal("Good", Prop<string>(gradeA, "verdict"));
        Assert.Equal(88, Prop<int>(gradeA, "score"));

        var dossierB = Prop<SongGradingDossier>(items[1], "dossier");
        Assert.Empty(dossierB.ProviderAttempts);
        Assert.Empty(dossierB.ChangeLog);
        Assert.Null(items[1].GetType().GetProperty("grade")!.GetValue(items[1]));

        var gradeC = Prop<object>(items[2], "grade");
        Assert.Equal("Excellent", Prop<string>(gradeC, "verdict"));
        Assert.Equal(97, Prop<int>(gradeC, "score"));

        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ExportDirectory_EmptyMatch_IssuesOnlyIdQuery()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        using (var seed = NewContext(dbName, root))
        {
            AddSongWithPath(seed, "/root/other/song.mp3", "Other");
        }

        var queryCount = 0;
        using var db = NewLoggedContext(dbName, root, () => queryCount++);
        var result = await QualityEndpoints.ExportDirectory("/root/empty", db, DossierFactory(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(0, Read<int>(result, "count"));
        Assert.Empty(Read<List<object>>(result, "items"));
        Assert.Equal(1, queryCount);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ExportLibrary_MultiChunk_PreservesOrderAndLeavesChangeTrackerEmpty()
    {
        const int songCount = 550; // Spans 2 chunks (500 + 50)
        var dbName = Guid.NewGuid().ToString("N");
        var tiedTime = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        using (var seed = NewContext(dbName))
        {
            var songs = new List<SongMetadata>(songCount);
            // Insert in reverse SourcePath order to ensure chunked export preserves SourcePath order.
            for (var i = songCount; i >= 1; i--)
            {
                songs.Add(new SongMetadata
                {
                    OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
                    SourcePath = $"/root/lib/track_{i:D4}.mp3",
                    FileName = $"track_{i:D4}.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 1_000_000,
                    LastModifiedUtc = tiedTime,
                    IndexedAtUtc = tiedTime,
                    Title = $"Track {i}",
                    Artist = "Artist",
                    EnrichmentStatus = EnrichmentStatus.Matched,
                });
            }
            songs.Add(new SongMetadata
            {
                OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
                SourcePath = "/root/lib/track_0000_deleted.mp3",
                FileName = "track_0000_deleted.mp3",
                Extension = ".mp3",
                FileSizeBytes = 1_000_000,
                LastModifiedUtc = tiedTime,
                IndexedAtUtc = tiedTime,
                DeletedAtUtc = tiedTime,
                Title = "Deleted",
                Artist = "Artist",
                EnrichmentStatus = EnrichmentStatus.Matched,
            });
            seed.Songs.AddRange(songs);
            seed.SaveChanges();

            // Attach attempts, changes, and grades across both chunks (leaving every 5th song ungraded).
            var attempts = new List<SongProviderAttempt>();
            var changes = new List<SongMetadataChange>();
            var grades = new List<SongQualityGrade>();
            for (var idx = 0; idx < songCount; idx++)
            {
                var song = songs[idx];
                if (idx % 3 == 0)
                {
                    attempts.Add(new SongProviderAttempt
                    {
                        SongId = song.Id,
                        Provider = EnrichmentProvider.MusicBrainzWeb,
                        Status = ProviderAttemptStatus.Matched,
                        AttemptedAtUtc = tiedTime,
                    });
                }
                if (idx % 4 == 0)
                {
                    changes.Add(new SongMetadataChange
                    {
                        SongId = song.Id,
                        FieldName = "Title",
                        OldValue = "Old",
                        NewValue = song.Title,
                        Source = "MusicBrainzWeb",
                        Confidence = 0.9,
                        CreatedAtUtc = tiedTime,
                        AppliedAtUtc = tiedTime,
                    });
                }
                if (idx % 5 != 0)
                {
                    grades.Add(new SongQualityGrade
                    {
                        SongId = song.Id,
                        OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
                        Score = 70,
                        Verdict = SongQualityVerdict.Good,
                        EnrichmentStatusAtGrade = "Matched",
                        PromptVersion = QualityGradingPrompt.Version,
                        Model = CurrentModel,
                        GradedAtUtc = tiedTime,
                    });
                    if (idx == 1)
                    {
                        // Tie on GradedAtUtc to verify highest Id wins in batched export.
                        grades.Add(new SongQualityGrade
                        {
                            SongId = song.Id,
                            OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
                            Score = 99,
                            Verdict = SongQualityVerdict.Excellent,
                            EnrichmentStatusAtGrade = "Matched",
                            PromptVersion = QualityGradingPrompt.Version,
                            Model = CurrentModel,
                            GradedAtUtc = tiedTime,
                        });
                    }
                }
            }
            seed.SongProviderAttempts.AddRange(attempts);
            seed.SongMetadataChanges.AddRange(changes);
            seed.SongQualityGrades.AddRange(grades);
            seed.SaveChanges();
        }

        using var db = NewContext(dbName);
        var result = await QualityEndpoints.ExportLibrary(db, DossierFactory(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal("library", Read<string>(result, "scope"));
        Assert.Equal(songCount, Read<int>(result, "count"));

        var items = Read<List<object>>(result, "items");
        Assert.Equal(songCount, items.Count);
        var paths = items.Select(i => Prop<SongGradingDossier>(i, "dossier").File.SourcePath).ToList();
        Assert.Equal(Enumerable.Range(1, songCount).Select(i => $"/root/lib/track_{i:D4}.mp3"), paths);

        // Track 549 (idx == 1 in reverse seed) had tied grades (70 and 99); highest Id (99) must win.
        var tiedItem = items[songCount - 2];
        var tiedGrade = Prop<object>(tiedItem, "grade");
        Assert.Equal(99, Prop<int>(tiedGrade, "score"));
        Assert.Equal("Excellent", Prop<string>(tiedGrade, "verdict"));

        // Track 550 (idx == 0 in reverse seed) was ungraded (idx % 5 == 0).
        Assert.Null(items[songCount - 1].GetType().GetProperty("grade")!.GetValue(items[songCount - 1]));

        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ExportBulk_ScalesQueryCountByChunkCountNotSongCount()
    {
        const int songCount = 600; // 2 chunks of 500 + 100 -> 1 + 3 * 2 = 7 queries
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        using (var seed = NewContext(dbName, root))
        {
            var songs = Enumerable.Range(1, songCount).Select(i => new SongMetadata
            {
                OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
                SourcePath = i <= 120 ? $"/root/dirA/track_{i:D4}.mp3" : $"/root/dirB/track_{i:D4}.mp3",
                FileName = $"track_{i:D4}.mp3",
                Extension = ".mp3",
                FileSizeBytes = 1_000_000,
                LastModifiedUtc = now,
                IndexedAtUtc = now,
                Title = $"Track {i}",
                Artist = "Artist",
                EnrichmentStatus = EnrichmentStatus.Matched,
            }).ToList();
            seed.Songs.AddRange(songs);
            seed.SaveChanges();

            seed.SongQualityGrades.AddRange(songs.Select(s => new SongQualityGrade
            {
                SongId = s.Id,
                OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
                Score = 85,
                Verdict = SongQualityVerdict.Good,
                EnrichmentStatusAtGrade = "Matched",
                PromptVersion = QualityGradingPrompt.Version,
                Model = CurrentModel,
                GradedAtUtc = now,
            }));
            seed.SaveChanges();
        }

        var libraryQueries = 0;
        using (var db = NewLoggedContext(dbName, root, () => libraryQueries++))
        {
            var libResult = await QualityEndpoints.ExportLibrary(db, DossierFactory(), CancellationToken.None);
            Assert.Equal(songCount, Read<int>(libResult, "count"));
            Assert.Equal(7, libraryQueries);
            Assert.Empty(db.ChangeTracker.Entries());
        }

        var dirQueries = 0;
        using (var db = NewLoggedContext(dbName, root, () => dirQueries++))
        {
            var dirResult = await QualityEndpoints.ExportDirectory("/root/dirA", db, DossierFactory(), CancellationToken.None);
            Assert.Equal(120, Read<int>(dirResult, "count"));
            Assert.Equal(4, dirQueries);
            Assert.Empty(db.ChangeTracker.Entries());
        }
    }

    private static MusicHoarderDbContext NewContext(string dbName, InMemoryDatabaseRoot? root = null)
    {
        var builder = new DbContextOptionsBuilder<MusicHoarderDbContext>();
        if (root is not null)
            builder.UseInMemoryDatabase(dbName, root);
        else
            builder.UseInMemoryDatabase(dbName);
        return new(builder.Options);
    }

    private static MusicHoarderDbContext NewLoggedContext(string dbName, InMemoryDatabaseRoot root, Action onQuery) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, root)
            .UseMemoryCache(QueryCacheBypass)
            .LogTo(
                (eventId, _) => eventId == CoreEventId.QueryExecutionPlanned,
                _ => onQuery())
            .Options);

    // One instance for the class: EF builds an internal service provider per distinct cache, and the
    // whole test process throws ManyServiceProvidersCreatedWarning once there are more than twenty.
    private static readonly NoCompiledQueryCache QueryCacheBypass = new();

    // Bypass EF Core's compiled-query cache (while still caching the model) so InMemory LogTo
    // emits CoreEventId.QueryExecutionPlanned on every query execution, not only on first compile.
    private sealed class NoCompiledQueryCache : IMemoryCache
    {
        private readonly MemoryCache _inner = new(new MemoryCacheOptions());

        public ICacheEntry CreateEntry(object key) => _inner.CreateEntry(key);
        public void Dispose() => _inner.Dispose();
        public void Remove(object key) => _inner.Remove(key);

        public bool TryGetValue(object key, out object? value)
        {
            if (key.GetType().Name.Contains("CompiledQueryCacheKey", StringComparison.Ordinal))
            {
                value = null;
                return false;
            }
            return _inner.TryGetValue(key, out value);
        }
    }

    private static SongMetadata AddSongWithPath(MusicHoarderDbContext db, string sourcePath, string title)
    {
        var song = new SongMetadata
        {
            OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = Path.GetExtension(sourcePath),
            FileSizeBytes = 1_000_000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = title,
            Artist = "Artist",
            EnrichmentStatus = EnrichmentStatus.Matched,
        };
        db.Songs.Add(song);
        db.SaveChanges();
        return song;
    }

    private static IQualityDossierFactory DossierFactory() =>
        new QualityDossierFactory(new StubDestinationResolver(), Opts());

    private sealed class StubDestinationResolver : IDestinationPathResolver
    {
        public string ResolvePath(SongMetadata song) => $"/dest/{song.FileName}";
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

    [Fact]
    public async Task GetSongs_SupportsEveryCategoryAndUnknownFallback()
    {
        using var db = NewContext();
        var t = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        // Flagged (NeedsReview + any verdict)
        var sFlaggedWrong = AddSong(db, 1, EnrichmentStatus.NeedsReview);
        AddGrade(db, sFlaggedWrong.Id, SongQualityVerdict.Wrong, 15, "NeedsReview", at: t);

        var sFlaggedGood = AddSong(db, 2, EnrichmentStatus.NeedsReview);
        AddGrade(db, sFlaggedGood.Id, SongQualityVerdict.Good, 75, "NeedsReview", at: t);

        // Silent (Matched + Wrong/Questionable)
        var sSilentWrong = AddSong(db, 3, EnrichmentStatus.Matched);
        AddGrade(db, sSilentWrong.Id, SongQualityVerdict.Wrong, 20, "Matched", at: t);

        var sSilentQuestionable = AddSong(db, 4, EnrichmentStatus.Matched);
        AddGrade(db, sSilentQuestionable.Id, SongQualityVerdict.Questionable, 55, "Matched", at: t);

        // Dismissed Silent Questionable — still in silent & questionable, excluded from wrong-or-questionable
        var sSilentDismissed = AddSong(db, 5, EnrichmentStatus.Matched);
        db.SongQualityGrades.Add(new SongQualityGrade
        {
            SongId = sSilentDismissed.Id,
            OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
            Score = 50,
            Verdict = SongQualityVerdict.Questionable,
            EnrichmentStatusAtGrade = "Matched",
            PromptVersion = QualityGradingPrompt.Version,
            Model = CurrentModel,
            GradedAtUtc = t,
            DismissedAtUtc = t.AddHours(1),
        });
        db.SaveChanges();

        // Verified (Matched + Excellent)
        var sVerified = AddSong(db, 6, EnrichmentStatus.Matched);
        AddGrade(db, sVerified.Id, SongQualityVerdict.Excellent, 96, "Matched", at: t);

        // Other (Matched + Good, Matched + Ungradeable)
        var sGood = AddSong(db, 7, EnrichmentStatus.Matched);
        AddGrade(db, sGood.Id, SongQualityVerdict.Good, 82, "Matched", at: t);

        var sUngradeable = AddSong(db, 8, EnrichmentStatus.Matched);
        AddGrade(db, sUngradeable.Id, SongQualityVerdict.Ungradeable, 0, "Matched", at: t);

        // Soft-deleted song must be excluded from every category and total.
        var sDeleted = AddSong(db, 9, EnrichmentStatus.Matched);
        sDeleted.DeletedAtUtc = t;
        db.SaveChanges();
        AddGrade(db, sDeleted.Id, SongQualityVerdict.Wrong, 5, "Matched", at: t);

        async Task<(int Total, int[] SongIds)> Query(string? category)
        {
            var res = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: category, take: 500);
            var ids = Read<List<object>>(res, "items").Select(r => Prop<int>(r, "songId")).ToArray();
            return (Read<int>(res, "total"), ids);
        }

        var (allTotal, allIds) = await Query("all");
        Assert.Equal(8, allTotal);
        Assert.Equal(8, allIds.Length);
        Assert.DoesNotContain(sDeleted.Id, allIds);

        var (unknownTotal, unknownIds) = await Query("unknown-category");
        Assert.Equal(allTotal, unknownTotal);
        Assert.Equal(allIds, unknownIds);

        var (flaggedTotal, flaggedIds) = await Query("flagged");
        Assert.Equal(2, flaggedTotal);
        Assert.Equal([sFlaggedWrong.Id, sFlaggedGood.Id], flaggedIds);

        var (silentTotal, silentIds) = await Query("silent");
        Assert.Equal(3, silentTotal);
        Assert.Equal([sSilentWrong.Id, sSilentDismissed.Id, sSilentQuestionable.Id], silentIds);

        var (verifiedTotal, verifiedIds) = await Query("verified");
        Assert.Equal(1, verifiedTotal);
        Assert.Equal([sVerified.Id], verifiedIds);

        var (wrongTotal, wrongIds) = await Query("wrong");
        Assert.Equal(2, wrongTotal);
        Assert.Equal([sFlaggedWrong.Id, sSilentWrong.Id], wrongIds);

        var (questionableTotal, questionableIds) = await Query("questionable");
        Assert.Equal(2, questionableTotal);
        Assert.Equal([sSilentDismissed.Id, sSilentQuestionable.Id], questionableIds);

        var (goodTotal, goodIds) = await Query("good");
        Assert.Equal(2, goodTotal);
        Assert.Equal([sFlaggedGood.Id, sGood.Id], goodIds);

        var (excellentTotal, excellentIds) = await Query("excellent");
        Assert.Equal(1, excellentTotal);
        Assert.Equal([sVerified.Id], excellentIds);

        var (ungradeableTotal, ungradeableIds) = await Query("ungradeable");
        Assert.Equal(1, ungradeableTotal);
        Assert.Equal([sUngradeable.Id], ungradeableIds);

        var (aiFlaggedTotal, aiFlaggedIds) = await Query("wrong-or-questionable");
        Assert.Equal(3, aiFlaggedTotal);
        Assert.Equal([sFlaggedWrong.Id, sSilentWrong.Id, sSilentQuestionable.Id], aiFlaggedIds);
        Assert.DoesNotContain(sSilentDismissed.Id, aiFlaggedIds);
    }

    [Fact]
    public async Task GetSongs_HandlesCaseInsensitiveAndNullEnrichmentStatusAtGrade()
    {
        using var db = NewContext();
        var sFlaggedLower = AddSong(db, 1, EnrichmentStatus.NeedsReview);
        AddGrade(db, sFlaggedLower.Id, SongQualityVerdict.Good, 75, "needsreview");

        var sFlaggedUpper = AddSong(db, 2, EnrichmentStatus.NeedsReview);
        AddGrade(db, sFlaggedUpper.Id, SongQualityVerdict.Wrong, 20, "NEEDSREVIEW");

        var sSilentMixed = AddSong(db, 3, EnrichmentStatus.Matched);
        AddGrade(db, sSilentMixed.Id, SongQualityVerdict.Questionable, 50, "MaTcHeD");

        var sVerifiedUpper = AddSong(db, 4, EnrichmentStatus.Matched);
        AddGrade(db, sVerifiedUpper.Id, SongQualityVerdict.Excellent, 98, "MATCHED");

        var sNullStatus = AddSong(db, 5, EnrichmentStatus.Matched);
        db.SongQualityGrades.Add(new SongQualityGrade
        {
            SongId = sNullStatus.Id,
            OwnerUserId = Api.Auth.WellKnownUsers.OwnerId,
            Score = 30,
            Verdict = SongQualityVerdict.Wrong,
            EnrichmentStatusAtGrade = null,
            PromptVersion = QualityGradingPrompt.Version,
            Model = CurrentModel,
            GradedAtUtc = DateTime.UtcNow,
        });
        db.SaveChanges();

        var flagged = Read<List<object>>(
            await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "flagged"), "items");
        Assert.Equal([sFlaggedUpper.Id, sFlaggedLower.Id], flagged.Select(r => Prop<int>(r, "songId")));

        var silent = Read<List<object>>(
            await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "silent"), "items");
        Assert.Equal([sSilentMixed.Id], silent.Select(r => Prop<int>(r, "songId")));

        var verified = Read<List<object>>(
            await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "verified"), "items");
        Assert.Equal([sVerifiedUpper.Id], verified.Select(r => Prop<int>(r, "songId")));

        var all = Read<List<object>>(
            await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "all"), "items");
        Assert.Equal(5, all.Count);
        Assert.Contains(all, r => Prop<int>(r, "songId") == sNullStatus.Id && Prop<string>(r, "bucket") == "other");
    }

    [Fact]
    public async Task GetSongs_ShortCircuitsPageQuery_WhenTotalIsZeroOrOffsetExceedsTotal()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        using (var seed = NewContext(dbName, root))
        {
            var s1 = AddSong(seed, 1, EnrichmentStatus.Matched);
            AddGrade(seed, s1.Id, SongQualityVerdict.Good, 80, "Matched");
            var s2 = AddSong(seed, 2, EnrichmentStatus.Matched);
            AddGrade(seed, s2.Id, SongQualityVerdict.Excellent, 95, "Matched");
        }

        // total == 0 (no matching category) -> only 1 query (CountAsync), no page query
        var emptyQueries = 0;
        using (var db = NewLoggedContext(dbName, root, () => emptyQueries++))
        {
            var res = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "flagged", skip: 0, take: 50);
            Assert.Equal(0, Read<int>(res, "total"));
            Assert.Empty(Read<List<object>>(res, "items"));
            Assert.Equal(1, emptyQueries);
        }

        // offset >= total -> only 1 query (CountAsync), no page query
        var pastEndQueries = 0;
        using (var db = NewLoggedContext(dbName, root, () => pastEndQueries++))
        {
            var res = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "all", skip: 2, take: 50);
            Assert.Equal(2, Read<int>(res, "total"));
            Assert.Equal(2, Read<int>(res, "skip"));
            Assert.Empty(Read<List<object>>(res, "items"));
            Assert.Equal(1, pastEndQueries);
        }

        // offset < total -> 2 queries (CountAsync + page query)
        var inBoundsQueries = 0;
        using (var db = NewLoggedContext(dbName, root, () => inBoundsQueries++))
        {
            var res = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "all", skip: 0, take: 1);
            Assert.Equal(2, Read<int>(res, "total"));
            Assert.Single(Read<List<object>>(res, "items"));
            Assert.Equal(2, inBoundsQueries);
        }
    }

    [Fact]
    public async Task GetSongs_MultiPageWalk_IsDeterministicAcrossTiedScoresAndTimestamps()
    {
        using var db = NewContext();
        var tiedTime = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        var expectedSongIds = new List<int>();
        for (var i = 1; i <= 11; i++)
        {
            var song = AddSong(db, i, EnrichmentStatus.Matched);
            AddGrade(db, song.Id, SongQualityVerdict.Wrong, 25, "Matched", at: tiedTime);
            expectedSongIds.Add(song.Id);
        }

        var walkedIds = new List<int>();
        for (var skip = 0; skip < 11; skip += 3)
        {
            var page = await QualityEndpoints.GetSongs(db, Opts(), CancellationToken.None, category: "wrong", skip: skip, take: 3);
            Assert.Equal(11, Read<int>(page, "total"));
            walkedIds.AddRange(Read<List<object>>(page, "items").Select(r => Prop<int>(r, "songId")));
        }

        Assert.Equal(expectedSongIds, walkedIds);
        Assert.Equal(walkedIds.Count, walkedIds.Distinct().Count());
    }

    [Theory]
    [InlineData("all")]
    [InlineData("flagged")]
    [InlineData("silent")]
    [InlineData("verified")]
    [InlineData("wrong-or-questionable")]
    public void BuildSongsPageQuery_TranslatesFilteringSortingAndPaginationToPostgresSql(string category)
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);

        var sql = QualityEndpoints.BuildSongsPageQuery(db, category: category, skip: 50, take: 100).ToQueryString();

        Assert.Contains("WHERE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CASE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", sql, StringComparison.OrdinalIgnoreCase);

        if (category is "flagged" or "silent" or "verified")
            Assert.Contains("lower(", sql, StringComparison.OrdinalIgnoreCase);

        if (category == "wrong-or-questionable")
            Assert.Contains("DismissedAtUtc", sql, StringComparison.Ordinal);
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
