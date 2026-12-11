using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Background sweep that keeps every song's lyric timing verdict current, fixes what it can, and gives songs
/// with no LRC AI-timed lyrics, in four passes with very different costs.
///
/// The <b>free pass</b> runs the arithmetic checks over any song that has never been judged. It touches no
/// API, so it is allowed to chew through the entire library as fast as the database will serve it — which is
/// how a pre-existing collection gets verdicts without a migration-time backfill.
///
/// The <b>probe pass</b> spends real transcription quota, so it is bounded per batch and every window goes
/// through <see cref="TranscriptionAudioBudget"/>, which keeps the sweeps out of the share left for manual runs. Songs the free pass flagged as Suspect go first; after
/// them come the <see cref="LyricsSyncStatus.Plausible"/> ones, which the free checks passed but no probe has
/// heard, because those checks only catch gross mistakes and an LRC a few seconds out sails through them. Only
/// a probe makes a song <see cref="LyricsSyncStatus.Ok"/>. A song that has burned its probe attempts is left
/// alone: the point of the budget is that an unfixable track cannot quietly consume the allowance the fixable
/// ones need.
///
/// The <b>re-sync pass</b> acts on what the probe found. A probe that proves one constant offset repairs the
/// LRC on the spot; one that finds the timing wrong in any way it cannot prove is fixed by a shift leaves the
/// song Suspect, and this pass then runs the same full transcription and forced alignment as the "Sync with
/// AI" button. It costs a whole song's audio,
/// so it is capped per day and draws on the same budget.
///
/// The <b>AI sync pass</b> transcribes songs that have no LRC at all, taking the newest and the oldest
/// additions in turn. It gets whatever background audio the probes, capped per day, leave over.
/// </summary>
public sealed partial class LyricsTimingCheckService(
    IServiceScopeFactory scopeFactory,
    LyricsTimingProbe probe,
    ILyricsTranscriptionService transcriber,
    TranscriptionAudioBudget budget,
    Settings.IRuntimeSettingsService runtimeSettings,
    IOptionsMonitor<LyricsTimingOptions> options,
    ILogger<LyricsTimingCheckService> logger,
    BackgroundWorkStatus? status = null) : BackgroundService
{
    /// <summary>
    /// When the probe pass may next spend quota. A probe that comes back empty-handed means the provider is
    /// refusing us or the budget is gone, and neither clears in the time it takes to run one more database
    /// batch — without this the free pass (which loops as fast as the DB will serve it) would drag a
    /// pointless, rate-limit-blocked probe attempt behind every single iteration.
    /// </summary>
    private DateTime _probeDeferredUntilUtc = DateTime.MinValue;

    /// <summary>The same, for the re-sync pass, which a closed budget or a busy provider stops just the same.</summary>
    private DateTime _resyncDeferredUntilUtc = DateTime.MinValue;

    /// <summary>The same, for the AI sync pass.</summary>
    private DateTime _autoSyncDeferredUntilUtc = DateTime.MinValue;

    private const int ResyncSongsPerPass = 3;

    /// <summary>Half from the newest end of the library, half from the oldest.</summary>
    private const int AutoSyncSongsPerPass = 4;

    /// <summary>
    /// Fewer letters than this in a transcription of a song with no official lyrics means nobody sang: Whisper
    /// fills an instrumental with a stock phrase or two ("Thank you for watching" is 20), which must not be
    /// shown as lyrics. A dozen sung English words is about fifty.
    /// </summary>
    private const int MinHeardLetters = 40;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Lyrics timing check service started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            status?.Working(BackgroundJobIds.Lyrics);
            try
            {
                worked = await RunFreePassAsync(stoppingToken);
                // Re-sync before probing: a song the last probe heard drifting is then re-synced, rather
                // than spending its second probe attempt on the same window first.
                worked |= await RunResyncPassAsync(stoppingToken);
                // A song with no LRC at all goes before checking an LRC that is most likely fine.
                worked |= await RunAutoSyncPassAsync(stoppingToken);
                worked |= await RunProbePassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Lyrics timing check sweep failed.");
                status?.Failing(
                    BackgroundJobIds.Lyrics, ex, DateTime.UtcNow.AddSeconds(options.CurrentValue.SweepIdleSeconds));
                await DelayAsync(stoppingToken);
                continue;
            }

            if (worked)
                continue;

            ReportIdle();

            if (!await DelayAsync(stoppingToken))
                break;
        }
    }

    private async Task<bool> DelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(options.CurrentValue.SweepIdleSeconds), ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// A sweep with nothing left to do is idle, unless a pass has been told "not now" and is sitting out its
    /// deferral, which is what the audio allowance and the provider's limits look like from here.
    /// </summary>
    private void ReportIdle()
    {
        if (status is null)
            return;

        var now = DateTime.UtcNow;
        var wait = new[]
            {
                (Pass: "AI sync", Until: _autoSyncDeferredUntilUtc),
                (Pass: "Re-sync", Until: _resyncDeferredUntilUtc),
                (Pass: "Timing probes", Until: _probeDeferredUntilUtc),
            }
            .Where(d => d.Until > now)
            .OrderBy(d => d.Until)
            .FirstOrDefault();

        if (wait.Pass is not null)
            status.Waiting(BackgroundJobIds.Lyrics, $"{wait.Pass} waits for the transcription audio allowance.", wait.Until);
        else
            status.Idle(BackgroundJobIds.Lyrics, now.AddSeconds(options.CurrentValue.SweepIdleSeconds));
    }

    private const int FreePassBatchSize = 500;

    // Single conditional batch UPDATE matching SaveTimingVerdictAsync's concurrency guards under
    // PostgreSQL READ COMMITTED (which re-checks the WHERE clause against the latest committed row
    // after waiting on any in-flight row lock).
    private const string BatchUpdateFreeVerdictsSql = """
        UPDATE "Songs" AS s
        SET "LyricsSyncStatus" = v.status,
            "LyricsSyncIssue" = v.issue,
            "LyricsSyncCheckedAtUtc" = @checkedAt
        FROM unnest(@ids, @checkedLrcs, @statuses, @issues)
            AS v(id, checked_lrc, status, issue)
        WHERE s."Id" = v.id
          AND s."DeletedAtUtc" IS NULL
          AND s."SyncedLyrics" = v.checked_lrc
          AND s."LyricsSyncStatus" <> @corrected
          AND (s."LyricsSyncStatus" = @notChecked OR s."LyricsSyncProbeAttempts" = 0)
        RETURNING s."Id" AS "Value"
        """;

    private sealed record FreePassCandidate(
        int Id,
        string? SyncedLyrics,
        int? DurationSeconds,
        double? LrclibDurationSeconds,
        string? Artist,
        string? Title,
        string FileName);

    /// <summary>
    /// Judges a batch of never-checked songs with the free arithmetic checks. Returns true when it did work,
    /// so the caller comes straight back for the next batch instead of sleeping.
    /// </summary>
    internal async Task<bool> RunFreePassAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        if (db.Database.IsRelational())
            return await RunRelationalFreePassAsync(db, ct);

        // Non-relational fallback (in-memory EF Core tests): keep per-song SaveTimingVerdictAsync path.
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .WhereDueForFreeTimingCheck()
            .OrderByDescending(s => s.Id)
            .Take(FreePassBatchSize)
            .ToListAsync(ct);

        if (songs.Count == 0)
            return false;

        var opts = options.CurrentValue;
        int judged = 0, suspect = 0;
        foreach (var song in songs)
        {
            var checkedLrc = song.SyncedLyrics;
            var verdict = LyricsTimingValidator.Check(song);
            if (!await SaveTimingVerdictAsync(db, song, checkedLrc, verdict, probe: null, opts, ct))
                continue;
            judged++;
            if (verdict.Status == LyricsSyncStatus.Suspect)
            {
                suspect++;
                logger.LogInformation(
                    "Lyrics timing looks wrong for {Track} (SongId={SongId}): {Issue}",
                    song.TrackLabel, song.Id, verdict.Issue);
            }
        }

        logger.LogInformation(
            "Lyrics timing free check: judged {Count} song(s), {Suspect} suspect.", judged, suspect);
        return true;
    }

    private async Task<bool> RunRelationalFreePassAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        // A generous batch: this pass is pure arithmetic over text we already hold.
        // Project only the columns needed for LyricsTimingValidator.Check and suspect logging.
        var candidates = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereDueForFreeTimingCheck()
            .OrderByDescending(s => s.Id)
            .Take(FreePassBatchSize)
            .Select(s => new FreePassCandidate(
                s.Id,
                s.SyncedLyrics,
                s.DurationSeconds,
                s.LrclibDurationSeconds,
                s.Artist,
                s.Title,
                s.FileName))
            .ToListAsync(ct);

        if (candidates.Count == 0)
            return false;

        var evaluated = new (FreePassCandidate Candidate, LyricsTimingVerdict Verdict, string? NormalizedIssue)[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var verdict = LyricsTimingValidator.Check(c.SyncedLyrics, c.DurationSeconds, c.LrclibDurationSeconds);
            var normalizedIssue = SongMetadata.NormalizeLyricsSyncIssue(verdict.Status, verdict.Issue);
            evaluated[i] = (c, verdict, normalizedIssue);
        }

        // Order input arrays by Id ascending to avoid lock-order deadlocks under concurrent updates.
        var orderedForUpdate = evaluated.OrderBy(e => e.Candidate.Id).ToArray();
        var ids = new int[orderedForUpdate.Length];
        var checkedLrcs = new string[orderedForUpdate.Length];
        var statuses = new int[orderedForUpdate.Length];
        var issues = new string?[orderedForUpdate.Length];
        for (var i = 0; i < orderedForUpdate.Length; i++)
        {
            var item = orderedForUpdate[i];
            ids[i] = item.Candidate.Id;
            checkedLrcs[i] = item.Candidate.SyncedLyrics!;
            statuses[i] = (int)item.Verdict.Status;
            issues[i] = item.NormalizedIssue;
        }

        var updatedIds = await db.Database
            .SqlQueryRaw<int>(
                BatchUpdateFreeVerdictsSql,
                new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = ids },
                new NpgsqlParameter("checkedLrcs", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = checkedLrcs },
                new NpgsqlParameter("statuses", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = statuses },
                new NpgsqlParameter("issues", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = issues },
                new NpgsqlParameter("checkedAt", NpgsqlDbType.TimestampTz) { Value = DateTime.UtcNow },
                new NpgsqlParameter("corrected", NpgsqlDbType.Integer) { Value = (int)LyricsSyncStatus.Corrected },
                new NpgsqlParameter("notChecked", NpgsqlDbType.Integer) { Value = (int)LyricsSyncStatus.NotChecked })
            .ToListAsync(ct);

        var updatedIdSet = updatedIds.ToHashSet();
        var judged = updatedIdSet.Count;
        var suspect = 0;
        foreach (var (candidate, verdict, _) in evaluated)
        {
            if (!updatedIdSet.Contains(candidate.Id))
                continue;
            if (verdict.Status == LyricsSyncStatus.Suspect)
            {
                suspect++;
                logger.LogInformation(
                    "Lyrics timing looks wrong for {Track} (SongId={SongId}): {Issue}",
                    SongMetadata.FormatTrackLabel(candidate.Artist, candidate.Title, candidate.FileName),
                    candidate.Id,
                    verdict.Issue);
            }
        }

        logger.LogInformation(
            "Lyrics timing free check: judged {Count} song(s), {Suspect} suspect.", judged, suspect);
        return true;
    }

    /// <summary>
    /// Probes a bounded batch of songs — flagged ones first, then ones only the free checks have vouched for —
    /// and records each verdict.
    /// </summary>
    internal async Task<bool> RunProbePassAsync(CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!opts.EnableProbeSweep || !await probe.IsAvailableAsync(ct).ConfigureAwait(false))
            return false;

        if (DateTime.UtcNow < _probeDeferredUntilUtc)
            return false;

        // A probe listens to a second window when it has a shift to prove, so a song is only started while
        // the share still covers that; otherwise the pass could spend up to twice its share.
        var probeCost = LyricsTimingProbe.MaxWindowsPerProbe * opts.ProbeWindowSeconds;
        var shareLeft = opts.ProbeAudioSecondsPerDay
            - await budget.SecondsLastDayAsync(TranscriptionPurpose.TimingProbe, ct);
        var batchSize = Math.Min(opts.SweepBatchSize, (int)(shareLeft / opts.ProbeWindowSeconds));
        if (shareLeft < probeCost || batchSize <= 0)
            return false;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var songs = await TakeAudibleAsync(
            db,
            db.Songs
                .IgnoreQueryFilters()
                .WhereDueForSuspectProbe(opts.MaxProbeAttempts)
                .InProbeOrder(),
            batchSize,
            ct);

        if (songs.Count < batchSize)
        {
            // Plausible means only the arithmetic has looked at it: nothing provably wrong, which a uniformly
            // shifted or carelessly timed LRC also satisfies. Newest first, so what was just added is checked
            // before the back catalogue.
            songs.AddRange(await TakeAudibleAsync(
                db,
                db.Songs
                    .IgnoreQueryFilters()
                    .WhereDueForUnconfirmedProbe(opts.ProbeUnconfirmedSongs)
                    .InProbeOrder(),
                batchSize - songs.Count,
                ct));
        }

        if (songs.Count == 0)
            return false;

        var probed = 0;
        foreach (var (song, path) in songs)
        {
            ct.ThrowIfCancellationRequested();

            if (probed > 0 && opts.ProbeAudioSecondsPerDay
                    - await budget.SecondsLastDayAsync(TranscriptionPurpose.TimingProbe, ct) < probeCost)
                break;

            var heardLrc = song.SyncedLyrics;
            LyricsProbeResult? result;
            try
            {
                result = await probe.ProbeAsync(song, path, TranscriptionPurpose.TimingProbe, ct);
            }
            catch (TranscriptionRateLimitedException ex)
            {
                // Out of budget, or the provider is rate-limiting us. Either way nothing was learned about
                // this song, so stop the batch and stand down until the limit has moved.
                _probeDeferredUntilUtc = DeferUntil(ex);
                logger.LogInformation(
                    "Lyrics timing probe deferred until {Until:HH:mm} UTC: {Reason}", _probeDeferredUntilUtc, ex.Message);
                break;
            }
            if (result is null)
                break;

            // Saved song by song, and even while shutting down: the audio is paid for, and a verdict lost with
            // the rest of the batch would be bought again after the restart.
            await SaveTimingVerdictAsync(db, song, heardLrc, free: null, result, opts, CancellationToken.None);
            probed++;
        }

        return probed > 0;
    }

    /// <summary>
    /// Re-syncs songs a probe has heard drifting: a full transcription, forced-aligned to the song's own
    /// lyric text, which then becomes what the player shows. Bounded by the daily cap and the audio budget.
    /// </summary>
    internal async Task<bool> RunResyncPassAsync(CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!opts.EnableAutoResync || !opts.EnableProbeSweep || !opts.EnableAiProbe || !await transcriber.IsAvailableAsync(ct).ConfigureAwait(false))
            return false;

        if (DateTime.UtcNow < _resyncDeferredUntilUtc)
            return false;

        var remaining = opts.AutoResyncPerDay - await budget.CountLastDayAsync(TranscriptionPurpose.AutoResync, ct);
        if (remaining <= 0)
            return false;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var songs = await TakeAudibleAsync(
            db,
            db.Songs
                .IgnoreQueryFilters()
                .WhereDueForAutoResync()
                .WhereFitsBackgroundAudioCeiling(opts.BackgroundAudioCeilingSeconds)
                .OrderBy(s => s.PreferredLyricsSource)
                .ThenByDescending(s => s.Id),
            Math.Min(remaining, ResyncSongsPerPass),
            ct);

        if (songs.Count == 0)
            return false;

        var resynced = 0;
        foreach (var (song, path) in songs)
        {
            ct.ThrowIfCancellationRequested();

            var wordsStamp = song.LyricsTextChangedAtUtc;
            TranscriptionResult? result = null;
            string? failure = null;
            try
            {
                result = await budget.SpendAsync(
                    TranscriptionPurpose.AutoResync,
                    TranscriptionAudioBudget.WholeSongSeconds(song),
                    retry => transcriber.TranscribeAsync(song, path, ct, retry),
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TranscriptionUnavailableException)
            {
                break;
            }
            catch (TranscriptionRateLimitedException ex)
            {
                // We never got an answer, so nothing about the song is recorded and it stays due.
                _resyncDeferredUntilUtc = DeferUntil(ex);
                logger.LogInformation(
                    "Lyrics auto re-sync deferred until {Until:HH:mm} UTC: {Reason}", _resyncDeferredUntilUtc, ex.Message);
                break;
            }
            catch (Exception ex)
            {
                // Recorded as failed, which takes it out of the queue: a song that cannot be transcribed would
                // otherwise be retried on every pass. The button can still try it again.
                logger.LogWarning(ex, "Lyrics auto re-sync failed for SongId={SongId}.", song.Id);
                failure = ex.Message;
            }

            // Stored against the song as it is now: the button may have re-synced it while this one ran.
            var stored = await db.WithSongLockedAsync(song.Id, async () =>
            {
                await db.Entry(song).ReloadAsync(ct);
                if (!await db.Songs.IgnoreQueryFilters().WhereDueForAutoResync().AnyAsync(s => s.Id == song.Id, ct))
                    return false;

                if (result is null)
                {
                    song.MarkTranscriptionFailed(failure ?? "The transcription returned nothing.");
                }
                else
                {
                    var applied = LyricsResync.Apply(song, result, wordsStamp);
                    logger.LogInformation(
                        "Lyrics auto re-sync for {Track} (SongId={SongId}): {Shown}, line timing {Verdict}.",
                        song.TrackLabel,
                        song.Id,
                        song.PreferredLyricsSource == PreferredLyricsSource.Transcribed ? "AI version shown" : "LRCLIB version shown",
                        result.LineTiming?.Verdict.ToString() ?? "not run");
                }

                await db.SaveChangesAsync(ct);
                return true;
            }, ct);

            if (stored)
                resynced++;
        }

        return resynced > 0;
    }

    /// <summary>
    /// Transcribes songs that have no LRC, newest and oldest additions in turn, until the background audio
    /// ceiling stops it. A song with official words gets them re-timed and shown; one without gets the AI's
    /// words, which the player shows only while there is nothing official, or an instrumental mark when the
    /// AI heard no singing.
    /// </summary>
    internal async Task<bool> RunAutoSyncPassAsync(CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!await transcriber.IsAvailableAsync(ct).ConfigureAwait(false) || !(await runtimeSettings.GetAsync(ct)).LyricsAutoSyncEnabled)
            return false;

        if (DateTime.UtcNow < _autoSyncDeferredUntilUtc)
            return false;

        List<(int Id, string Path)> picked;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var due = db.Songs
                .IgnoreQueryFilters()
                .WhereDueForAutoSync()
                .WhereFitsBackgroundAudioCeiling(opts.BackgroundAudioCeilingSeconds);
            var newest = await TakeAudibleAsync(
                db,
                due.OrderByDescending(LyricsTimingQueries.AddedAt).ThenByDescending(s => s.Id),
                AutoSyncSongsPerPass / 2,
                ct);
            var oldest = await TakeAudibleAsync(
                db,
                due.OrderBy(LyricsTimingQueries.AddedAt).ThenBy(s => s.Id),
                AutoSyncSongsPerPass / 2,
                ct);
            picked = newest.Zip(oldest, (n, o) => new[] { n, o })
                .SelectMany(pair => pair)
                .Concat(newest.Skip(oldest.Count))
                .Concat(oldest.Skip(newest.Count))
                .DistinctBy(p => p.Song.Id)
                .Select(p => (p.Song.Id, p.Path))
                .ToList();
        }

        if (picked.Count == 0)
            return false;

        var synced = 0;
        foreach (var (id, path) in picked)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await AutoSyncSongAsync(id, path, ct))
                    synced++;
            }
            catch (TranscriptionUnavailableException)
            {
                break;
            }
            catch (TranscriptionRateLimitedException ex)
            {
                _autoSyncDeferredUntilUtc = DeferUntil(ex);
                logger.LogInformation(
                    "Lyrics AI sync deferred until {Until:HH:mm} UTC: {Reason}", _autoSyncDeferredUntilUtc, ex.Message);
                break;
            }
        }

        return synced > 0;
    }

    /// <summary>
    /// Transcribes one song and saves the outcome on its own, so a restart mid-pass loses at most the song in
    /// flight. A transcription takes up to a minute, in which a lyrics re-check or the AI button may have
    /// changed the song, so it is read again under the song's row lock before anything is written, and the
    /// result is dropped unless the song is still due for the same words.
    /// </summary>
    private async Task<bool> AutoSyncSongAsync(int id, string path, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var due = db.Songs.IgnoreQueryFilters().WhereDueForAutoSync();
        var song = await due.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (song is null)
            return false;

        var wordsBefore = (song.PlainLyrics, song.LyricsTextChangedAtUtc);
        TranscriptionResult? result = null;
        string? failure = null;
        try
        {
            result = await budget.SpendAsync(
                TranscriptionPurpose.AutoSync,
                TranscriptionAudioBudget.WholeSongSeconds(song),
                retry => transcriber.TranscribeAsync(song, path, ct, retry),
                ct);
        }
        catch (Exception ex) when (ex is not (TranscriptionRateLimitedException or TranscriptionUnavailableException)
            && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Lyrics AI sync failed for SongId={SongId}.", id);
            failure = ex.Message;
        }

        // New official words make the result stale even when the song is still due: it was made without
        // them, and storing it would record the song as transcribed for words it never heard aligned.
        var stored = await db.WithSongLockedAsync(id, async () =>
        {
            await db.Entry(song).ReloadAsync(ct);
            if (!await due.AnyAsync(s => s.Id == id, ct)
                || (song.PlainLyrics, song.LyricsTextChangedAtUtc) != wordsBefore)
            {
                return false;
            }

            if (result is null)
                song.MarkTranscriptionFailed(failure ?? "The transcription returned nothing.");
            else
                ApplyAutoSync(song, result, wordsBefore.LyricsTextChangedAtUtc);

            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

        if (!stored)
        {
            logger.LogInformation(
                "Lyrics AI sync for SongId={SongId} dropped: the song changed while it was transcribed.", id);
        }

        return true;
    }

    private void ApplyAutoSync(SongMetadata song, TranscriptionResult result, DateTime? wordsStamp)
    {
        if (!result.AlignedToReference
            && string.IsNullOrWhiteSpace(song.PlainLyrics)
            && HeardLetters(result) < MinHeardLetters)
        {
            song.ApplyHeardNoSinging(result.Model);
            logger.LogInformation(
                "Lyrics AI sync for {Track} (SongId={SongId}): no singing heard, marked instrumental.",
                song.TrackLabel,
                song.Id);
            return;
        }

        LyricsResync.Apply(song, result, wordsStamp);
        logger.LogInformation(
            "Lyrics AI sync for {Track} (SongId={SongId}): {Outcome}.",
            song.TrackLabel,
            song.Id,
            result.AlignedToReference ? "official lyrics timed and now shown" : "transcribed from the audio");
    }

    /// <summary>
    /// Letters, not words, because Japanese, Chinese and Thai transcripts have no spaces between words. Read
    /// from both texts, since a transcript can come back without timestamps.
    /// </summary>
    private static int HeardLetters(TranscriptionResult result)
        => Math.Max(
            CountLetters(result.SyncedLyrics is null ? null : LrcTimestamp().Replace(result.SyncedLyrics, " ")),
            CountLetters(result.PlainLyrics));

    private static int CountLetters(string? text) => text?.Count(char.IsLetter) ?? 0;

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex LrcTimestamp();

    private static async Task<List<(SongMetadata Song, string Path)>> TakeAudibleAsync(
        MusicHoarderDbContext db, IQueryable<SongMetadata> candidates, int count, CancellationToken ct)
    {
        if (count <= 0)
            return [];

        var picked = new List<(int Id, string Path)>(count);
        await foreach (var candidate in candidates
            .Select(s => new { s.Id, s.DestinationPath, s.SourcePath })
            .AsAsyncEnumerable()
            .WithCancellation(ct))
        {
            if (SongsEndpoints.ResolveAudioFilePath(candidate.DestinationPath, candidate.SourcePath) is not { } path)
                continue;
            picked.Add((candidate.Id, path));
            if (picked.Count == count)
                break;
        }

        if (picked.Count == 0)
            return [];

        var ids = picked.Select(p => p.Id).ToList();
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
        return [.. picked.Select(p => (songs[p.Id], p.Path))];
    }

    /// <summary>
    /// When a pass that was told "not now" may try again: when it was told, but between a minute and an hour,
    /// so a provider answer of "tomorrow" costs one cheap refusal an hour rather than a stalled sweep.
    /// </summary>
    private static DateTime DeferUntil(TranscriptionRateLimitedException ex)
    {
        var wait = ex.RetryAfter ?? TimeSpan.Zero;
        if (wait < TimeSpan.FromMinutes(1))
            wait = TimeSpan.FromMinutes(1);
        if (wait > TimeSpan.FromHours(1))
            wait = TimeSpan.FromHours(1);
        return DateTime.UtcNow + wait;
    }

    /// <summary>
    /// Saves a timing verdict under the song's row lock: the free checks' (<paramref name="free"/>), then the
    /// probe's (<paramref name="probe"/>), either of which may be absent. Nothing is saved when the LRC changed
    /// since <paramref name="checkedLrc"/> was read: the verdict, and any offset the probe would apply, is about
    /// the lines that were checked, and a shift applied to newer lines would move them by an offset nobody
    /// measured for them. Nor is it saved on a song deleted meanwhile. Returns whether it was saved. Every
    /// timing verdict is saved here: the free pass, the probe sweep and the "verify timing" button.
    ///
    /// The free checks' verdict never replaces one a probe heard on the same lines, whatever it says: a Plausible
    /// says less than what the audio showed, and a Suspect or Unverifiable from arithmetic alone would undo a
    /// heard Ok or shift (and a free Suspect on a probed row would queue it for a paid re-sync).
    /// </summary>
    internal static Task<bool> SaveTimingVerdictAsync(
        MusicHoarderDbContext db, SongMetadata song, string? checkedLrc, LyricsTimingVerdict? free,
        LyricsProbeResult? probe, LyricsTimingOptions opts, CancellationToken ct)
        => db.UpdateLatestAsync(song, () =>
        {
            if (song.IsDeleted || song.SyncedLyrics != checkedLrc)
                return false;
            if (free is not null && !song.LyricsSyncHeard)
                song.ApplyLyricsSyncVerdict(free.Status, free.Issue);
            if (probe is not null)
            {
                song.RecordLyricsSyncProbeAttempt();
                ApplyProbeResult(song, probe, opts);
            }
            return true;
        }, ct);

    /// <summary>
    /// Writes a probe verdict onto the song, repairing the LRC when the probe proved one constant offset.
    /// Shared with the on-demand endpoint so the button and the sweep can never disagree.
    /// </summary>
    internal static void ApplyProbeResult(SongMetadata song, LyricsProbeResult result, LyricsTimingOptions opts)
    {
        if (result.Status == LyricsSyncStatus.Corrected)
        {
            var shifted = LyricsTimingValidator.ShiftLrc(song.SyncedLyrics, result.OffsetSeconds);
            if (shifted is not null)
            {
                song.ApplyLyricsSyncOffset(
                    shifted, (int)Math.Round(result.OffsetSeconds * 1000), result.Confidence, LyricsTimingProbe.ShiftVersion);
                return;
            }

            // Nothing to shift after all — record it honestly rather than claiming a repair.
            song.ApplyLyricsSyncVerdict(
                LyricsSyncStatus.Unverifiable, "the lyrics could not be re-timed", result.Confidence);
            return;
        }

        song.ApplyLyricsSyncVerdict(result.Status, result.Issue, result.Confidence);
    }
}

public static class LyricsTimingQueries
{
    /// <summary>
    /// Songs whose LRC timing can meaningfully be judged: a real, live, non-demo row that actually holds
    /// synced lyrics. Everything else has no timestamps to be wrong about.
    /// </summary>
    public static IQueryable<SongMetadata> WhereEligibleForLyricsTimingCheck(this IQueryable<SongMetadata> query)
        => query
            .Where(s => s.DeletedAtUtc == null)
            .Where(s => !s.IsSynthetic)
            .ExcludingDemoTenant()
            .Where(s => s.SyncedLyrics != null && s.SyncedLyrics != string.Empty);

    /// <summary>
    /// Songs whose timing the background probe may spend budget on: eligible, the library owner's, and still
    /// showing their LRCLIB lyrics. A song whose player already shows an AI-synced version would be paying to
    /// judge lyrics nobody sees.
    /// </summary>
    public static IQueryable<SongMetadata> WhereEligibleForLyricsTimingProbe(this IQueryable<SongMetadata> query)
        => query
            .WhereEligibleForLyricsTimingCheck()
            .OnlyLibraryOwner()
            .Where(s => s.PreferredLyricsSource == PreferredLyricsSource.Lrclib);

    /// <summary>
    /// Songs the free pass has not judged yet. An Ok no probe has heard is judged again: only an API from before
    /// <see cref="LyricsSyncStatus.Plausible"/> writes one (the free checks' pass, saved as Ok), which an older
    /// API still running beside this one during a start-first deploy may do after the migration has moved the rest.
    /// </summary>
    public static IQueryable<SongMetadata> WhereDueForFreeTimingCheck(this IQueryable<SongMetadata> query)
        => query
            .WhereEligibleForLyricsTimingCheck()
            .Where(s => s.LyricsSyncStatus == LyricsSyncStatus.NotChecked
                || (s.LyricsSyncStatus == LyricsSyncStatus.Ok && s.LyricsSyncProbeAttempts == 0));

    /// <summary>The probe pass's first call: songs the free checks flagged, until they have used up their attempts.</summary>
    public static IQueryable<SongMetadata> WhereDueForSuspectProbe(this IQueryable<SongMetadata> query, int maxAttempts)
        => query
            .WhereEligibleForLyricsTimingProbe()
            .Where(s => s.LyricsSyncStatus == LyricsSyncStatus.Suspect)
            .Where(s => s.LyricsSyncProbeAttempts < maxAttempts);

    /// <summary>
    /// The probe pass's second call, behind every suspect: songs the free checks passed and no probe has heard
    /// (<see cref="LyricsSyncStatus.Plausible"/>). None while <see cref="LyricsTimingOptions.ProbeUnconfirmedSongs"/>
    /// is off.
    /// </summary>
    public static IQueryable<SongMetadata> WhereDueForUnconfirmedProbe(
        this IQueryable<SongMetadata> query, bool probeUnconfirmedSongs)
        => (probeUnconfirmedSongs ? query : query.Where(_ => false))
            .WhereEligibleForLyricsTimingProbe()
            .Where(s => s.LyricsSyncStatus == LyricsSyncStatus.Plausible);

    /// <summary>
    /// The order the probe pass takes due songs in: the fewest attempts first, then the highest id, so the newest
    /// additions are heard before the back catalogue.
    /// </summary>
    public static IOrderedQueryable<SongMetadata> InProbeOrder(this IQueryable<SongMetadata> query)
        => query.OrderBy(s => s.LyricsSyncProbeAttempts).ThenByDescending(s => s.Id);

    /// <summary>When a song was added to the library; the order the AI sync pass takes songs in, from both ends.</summary>
    public static readonly System.Linq.Expressions.Expression<Func<SongMetadata, DateTime>> AddedAt =
        s => s.AcquiredAtUtc ?? s.IndexedAtUtc;

    /// <summary>
    /// Songs the re-sync pass should transcribe: a probe heard the timing go wrong in a way it would not fix by
    /// shifting (drifting, or an offset it could not prove), the song has official lyric text to align to, and it has never
    /// been transcribed — so a transcription someone asked for, kept or declined is never overwritten, and a
    /// failed one is not retried in a loop.
    ///
    /// <para>
    /// Also, once each, songs already showing a re-sync of their LRC made before the line timer existed: that
    /// re-sync timed every line, guessing the unheard ones. A new one lets the timer decide whether the AI
    /// version stays or the LRC comes back (<see cref="LyricsResync.Apply"/>), and either way stores a timing, so
    /// the song is not due again. They come after the songs a probe heard drifting.
    /// </para>
    /// </summary>
    public static IQueryable<SongMetadata> WhereDueForAutoResync(this IQueryable<SongMetadata> query)
        => query
            .WhereEligibleForLyricsTimingCheck()
            .OnlyLibraryOwner()
            .Where(s => s.IsInstrumental != true)
            .Where(s =>
                (s.PreferredLyricsSource == PreferredLyricsSource.Lrclib
                    && s.LyricsSyncStatus == LyricsSyncStatus.Suspect
                    && s.LyricsSyncProbeAttempts > 0
                    && s.TranscriptionStatus == TranscriptionStatus.NotRequested
                    && s.PlainLyrics != null && s.PlainLyrics != string.Empty)
                || (s.PreferredLyricsSource == PreferredLyricsSource.Transcribed
                    && s.TranscriptionStatus == TranscriptionStatus.Completed
                    && s.TranscriptionAlignedToReference
                    && s.LyricsLineTimingJson == null));

    /// <summary>
    /// Songs the AI sync pass should transcribe: the library owner's, live, not a duplicate, no LRC, a known
    /// length (the audio meter cannot count a song of unknown length honestly), and lyrics already looked up
    /// (or impossible to look up, having no title or artist). Each is transcribed once, and again whenever its official words
    /// are not the ones its last transcription was made for, which a lyrics re-check brings: that is what
    /// turns an AI guess into the official words re-timed. A failed transcription waits for the same. A song
    /// the AI heard no singing in stays out until official words arrive.
    /// </summary>
    public static IQueryable<SongMetadata> WhereDueForAutoSync(this IQueryable<SongMetadata> query)
        => query
            .Where(s => s.DeletedAtUtc == null)
            .Where(s => !s.IsSynthetic)
            .OnlyLibraryOwner()
            .Where(s => !s.IsDuplicate)
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched || s.EnrichmentStatus == EnrichmentStatus.NeedsReview)
            .Where(s => s.SyncedLyrics == null || s.SyncedLyrics == string.Empty)
            .Where(s => s.DurationSeconds > 0 || s.DurationMs > 0)
            .Where(s => s.IsInstrumental != true || (s.PlainLyrics != null && s.PlainLyrics != string.Empty))
            .Where(s => s.LyricsStatus == LyricsStatus.Fetched
                || s.LyricsStatus == LyricsStatus.NotFound
                || s.LyricsStatus == LyricsStatus.Failed
                || (s.LyricsStatus == LyricsStatus.NotFetched
                    && (string.IsNullOrWhiteSpace(s.Title) || string.IsNullOrWhiteSpace(s.Artist))))
            .Where(s => s.TranscriptionStatus == TranscriptionStatus.NotRequested
                || (s.PlainLyrics != null && s.PlainLyrics != string.Empty
                    && s.LyricsTextChangedAtUtc != s.TranscriptionWordsStampUtc));

    public static IQueryable<SongMetadata> WhereFitsBackgroundAudioCeiling(
        this IQueryable<SongMetadata> query, int ceilingSeconds)
        => query.Where(s => (s.DurationSeconds > 0 ? s.DurationSeconds.Value
                : s.DurationMs > 0 ? s.DurationMs.Value / 1000.0
                : TranscriptionAudioBudget.UnknownDurationSeconds)
            <= ceilingSeconds);
}
