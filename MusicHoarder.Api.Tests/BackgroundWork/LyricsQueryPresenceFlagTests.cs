using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.BackgroundWork.Insights;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.BackgroundWork;

/// <summary>
/// Guards that hot lyrics queries (<see cref="LyricsInsight"/>, <see cref="LyricsTimingQueries"/>,
/// and <see cref="EnrichmentQueries"/>) read stored presence booleans rather than detoasting large
/// lyrics text columns in PostgreSQL, while preserving identical behavior for null, empty, and
/// non-empty lyrics states.
/// </summary>
public sealed class LyricsQueryPresenceFlagTests
{
    private static readonly string[] AllLyricsTextColumns =
    [
        nameof(SongMetadata.SyncedLyrics),
        nameof(SongMetadata.PlainLyrics),
        nameof(SongMetadata.TranscribedSyncedLyrics),
        nameof(SongMetadata.TranscribedPlainLyrics),
    ];

    // Matches every occurrence of a transcribed text column in generated Npgsql SQL and confirms
    // it is immediately preceded by a CASE WHEN s."HasTranscribedLyrics" guard.
    private static readonly Regex GuardedTranscribedColumnPattern = new(
        @"CASE\s+WHEN\s+s\.""HasTranscribedLyrics""\s+THEN\s+s\.""Transcribed(?:Synced|Plain)Lyrics""\s+IS\s+NOT\s+NULL\s+AND\s+s\.""Transcribed(?:Synced|Plain)Lyrics""\s*<>\s*''",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    [Fact]
    public void LyricsInsight_FactGroupsQuery_uses_presence_flags_and_guards_transcribed_columns()
    {
        using var db = NewNpgsqlContext();

        var sql = LyricsInsight.FactGroupsQuery(db).ToQueryString();

        Assert.Contains("\"HasSyncedLyrics\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"HasPlainLyrics\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"SyncedLyrics\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"PlainLyrics\"", sql, StringComparison.Ordinal);

        AssertTranscribedColumnsAreCaseWhenGuarded(sql, expectPlain: true);
    }

    [Fact]
    public void LyricsInsight_RecentTranscribedQuery_guards_TranscribedSyncedLyrics_with_HasTranscribedLyrics()
    {
        using var db = NewNpgsqlContext();
        var monthAgo = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        var sql = LyricsInsight.RecentTranscribedQuery(db, monthAgo).ToQueryString();

        Assert.DoesNotContain("\"SyncedLyrics\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"PlainLyrics\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"TranscribedPlainLyrics\"", sql, StringComparison.Ordinal);

        AssertTranscribedColumnsAreCaseWhenGuarded(sql, expectPlain: false);
    }

    [Fact]
    public void LyricsInsight_AiSyncMapQuery_uses_HasSyncedLyrics_without_lyrics_text_columns()
    {
        using var db = NewNpgsqlContext();

        var sql = LyricsInsight.AiSyncMapQuery(db).ToQueryString();

        Assert.Contains("\"HasSyncedLyrics\"", sql, StringComparison.Ordinal);
        AssertNoLyricsTextColumns(sql);
    }

    [Fact]
    public void LyricsTimingQueries_WhereEligibleForLyricsTimingCheck_uses_HasSyncedLyrics()
    {
        using var db = NewNpgsqlContext();

        var sql = db.Songs.AsNoTracking()
            .WhereEligibleForLyricsTimingCheck()
            .Select(s => s.Id)
            .ToQueryString();

        Assert.Contains("\"HasSyncedLyrics\"", sql, StringComparison.Ordinal);
        AssertNoLyricsTextColumns(sql);
    }

    [Fact]
    public void LyricsTimingQueries_WhereDueForAutoResync_uses_presence_flags()
    {
        using var db = NewNpgsqlContext();

        var sql = db.Songs.AsNoTracking()
            .WhereDueForAutoResync()
            .Select(s => s.Id)
            .ToQueryString();

        Assert.Contains("\"HasSyncedLyrics\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"HasPlainLyrics\"", sql, StringComparison.Ordinal);
        AssertNoLyricsTextColumns(sql);
    }

    [Fact]
    public void LyricsTimingQueries_WhereDueForAutoSync_uses_presence_flags()
    {
        using var db = NewNpgsqlContext();

        var sql = db.Songs.AsNoTracking()
            .WhereDueForAutoSync()
            .Select(s => s.Id)
            .ToQueryString();

        Assert.Contains("\"HasSyncedLyrics\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"HasPlainLyrics\"", sql, StringComparison.Ordinal);
        AssertNoLyricsTextColumns(sql);
    }

    [Fact]
    public void EnrichmentQueries_WhereReadyForLyricsRecheck_and_WhereMissingPlainLyrics_use_presence_flags()
    {
        using var db = NewNpgsqlContext();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        var recheckSql = db.Songs.AsNoTracking()
            .WhereReadyForLyricsRecheck(now, sourcesChangedAt: null)
            .Select(s => s.Id)
            .ToQueryString();

        Assert.Contains("\"HasSyncedLyrics\"", recheckSql, StringComparison.Ordinal);
        AssertNoLyricsTextColumns(recheckSql);

        var plainOnlyRecheckSql = db.Songs.AsNoTracking()
            .WhereMissingPlainLyrics()
            .WhereReadyForLyricsRecheck(now, sourcesChangedAt: null)
            .Select(s => s.Id)
            .ToQueryString();

        Assert.Contains("\"HasSyncedLyrics\"", plainOnlyRecheckSql, StringComparison.Ordinal);
        Assert.Contains("\"HasPlainLyrics\"", plainOnlyRecheckSql, StringComparison.Ordinal);
        AssertNoLyricsTextColumns(plainOnlyRecheckSql);
    }

    [Fact]
    public async Task The_recheck_sweep_skips_songs_whose_lyrics_the_owner_wrote_or_cleared()
    {
        using var h = new BackgroundWorkHarness();
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(1, s => s.ApplyManualLyrics(null, "my line", instrumental: false))));
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(2, s => s.ApplyManualLyrics(null, null, instrumental: false))));
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(3, s => s.MarkLyricsNotFound())));

        using var scope = h.Scope();
        var due = await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().Songs.AsNoTracking()
            .WhereReadyForLyricsRecheck(h.Now)
            .Select(s => s.Id)
            .ToListAsync();

        Assert.Equal([3], due);
    }

    [Fact]
    public async Task Presence_flag_queries_treat_null_empty_and_non_empty_lyrics_identically()
    {
        using var h = new BackgroundWorkHarness();
        var now = h.Now;

        // 1: Null lyrics -> not eligible for timing check, due for auto-sync, due for recheck
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(1, s =>
        {
            s.LyricsStatus = LyricsStatus.Fetched;
            s.SyncedLyrics = null;
            s.PlainLyrics = null;
            s.TranscribedSyncedLyrics = null;
            s.TranscribedPlainLyrics = null;
        })));

        // 2: Empty-string lyrics -> same as null across all queries; not due for auto-sync because its transcription completed
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(2, s =>
        {
            s.LyricsStatus = LyricsStatus.Fetched;
            s.SyncedLyrics = "";
            s.PlainLyrics = "";
            s.TranscribedSyncedLyrics = "";
            s.TranscribedPlainLyrics = "";
            s.TranscribedAtUtc = now.AddHours(-2);
            s.TranscriptionStatus = TranscriptionStatus.Completed;
        })));

        // 3: Non-empty plain lyrics only -> not eligible for timing check, due for auto-sync & recheck
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(3, s =>
        {
            s.LyricsStatus = LyricsStatus.Fetched;
            s.SyncedLyrics = "";
            s.PlainLyrics = "plain line";
        })));

        // 4: Non-empty synced lyrics -> eligible for timing check, NOT due for auto-sync or recheck
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(4, s =>
        {
            s.LyricsStatus = LyricsStatus.Fetched;
            s.SyncedLyrics = "[00:01.00] synced line";
            s.PlainLyrics = "synced line";
        })));

        // 5: Transcribed plain only (HasTranscribedLyrics == true, TranscribedSyncedLyrics == "")
        h.Seed(db => db.Songs.Add(BackgroundWorkTestData.NewSong(5, s =>
        {
            s.LyricsStatus = LyricsStatus.NotFound;
            s.TranscribedSyncedLyrics = "";
            s.TranscribedPlainLyrics = "heard words";
            s.TranscribedAtUtc = now.AddHours(-1);
            s.TranscriptionStatus = TranscriptionStatus.Completed;
        })));

        var detail = await h.DescribeAsync(BackgroundJobIds.Lyrics);
        var breakdown = detail.Panel<BreakdownPanelDto>("Where every song's lyrics come from");
        Assert.Equal(5, breakdown.Total);
        Assert.Equal(2, breakdown.Segment("not-found"));
        Assert.Equal(1, breakdown.Segment("plain-only"));
        Assert.Equal(1, breakdown.Segment("lrclib-synced"));
        Assert.Equal(1, breakdown.Segment("ai-written"));

        using var scope = h.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var autoSyncDue = await db.Songs.AsNoTracking()
            .WhereDueForAutoSync()
            .OrderBy(s => s.Id)
            .Select(s => s.Title)
            .ToListAsync();
        Assert.Equal(["Song 1", "Song 3"], autoSyncDue);

        var timingEligible = await db.Songs.AsNoTracking()
            .WhereEligibleForLyricsTimingCheck()
            .Select(s => s.Title)
            .ToListAsync();
        Assert.Equal(["Song 4"], timingEligible);

        var recheckDue = await db.Songs.AsNoTracking()
            .WhereReadyForLyricsRecheck(now)
            .OrderBy(s => s.Id)
            .Select(s => s.Title)
            .ToListAsync();
        Assert.Equal(["Song 1", "Song 2", "Song 3", "Song 5"], recheckDue);

        var missingPlainRecheck = await db.Songs.AsNoTracking()
            .WhereMissingPlainLyrics()
            .WhereReadyForLyricsRecheck(now)
            .OrderBy(s => s.Id)
            .Select(s => s.Title)
            .ToListAsync();
        Assert.Equal(["Song 1", "Song 2", "Song 5"], missingPlainRecheck);

        var recentTranscribed = await LyricsInsight.RecentTranscribedQuery(db, now.AddDays(-30))
            .OrderBy(r => r.At)
            .ToListAsync();
        Assert.Equal(2, recentTranscribed.Count);
        Assert.All(recentTranscribed, r => Assert.False(r.HasSynced));
    }

    private static void AssertNoLyricsTextColumns(string sql)
    {
        foreach (var column in AllLyricsTextColumns)
            Assert.DoesNotContain($"\"{column}\"", sql, StringComparison.Ordinal);
    }

    private static void AssertTranscribedColumnsAreCaseWhenGuarded(string sql, bool expectPlain)
    {
        Assert.Contains("\"TranscribedSyncedLyrics\"", sql, StringComparison.Ordinal);
        if (expectPlain)
            Assert.Contains("\"TranscribedPlainLyrics\"", sql, StringComparison.Ordinal);

        // Strip every properly CASE WHEN-guarded transcribed expression and verify no unguarded
        // references to TranscribedSyncedLyrics or TranscribedPlainLyrics remain anywhere in the SQL.
        var stripped = GuardedTranscribedColumnPattern.Replace(sql, string.Empty);
        Assert.DoesNotContain("\"TranscribedSyncedLyrics\"", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("\"TranscribedPlainLyrics\"", stripped, StringComparison.Ordinal);
    }

    private static MusicHoarderDbContext NewNpgsqlContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseNpgsql("Host=unused")
            .Options);
}
