using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Enrichment;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// The transcribe endpoint promotes a re-sync of the song's OWN lyrics to the display/file default
/// (that is what "re-sync the timestamps" has to mean to be visible), but never promotes a
/// transcription the AI invented the words for — that must stay a side-by-side candidate.
/// </summary>
public class TranscribeLyricsEndpointTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-transcribe-test-");

    public void Dispose()
    {
        try { _tmpDir.Delete(recursive: true); }
        catch { /* best-effort */ }
    }

    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private static IOptions<MusicEnricherOptions> Storage(StorageMode mode) =>
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            StorageMode = mode,
        });

    [Theory]
    [InlineData(StorageMode.Hosted, LibraryBuildStatus.Done)]
    [InlineData(StorageMode.Folders, LibraryBuildStatus.Pending)]
    public async Task new_display_lyrics_requeue_a_built_song_only_where_its_file_carries_them(
        StorageMode storageMode, LibraryBuildStatus expected)
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        var transcriber = new FakeTranscriber(new TranscriptionResult(
            "[00:02.10]official line one", "official line one", "whisper-1", AlignedToReference: true));

        AssertRetag(await SongsEndpoints.TranscribeLyrics(
            song.Id, db, transcriber, TestBudget.Over(db), Storage(storageMode), CancellationToken.None), "RetagQueued");
        Assert.Equal(PreferredLyricsSource.Transcribed, song.PreferredLyricsSource);

        song.LibraryBuildStatus = LibraryBuildStatus.Done;
        await db.SaveChangesAsync();
        AssertRetag(await SongsEndpoints.SetPreferredLyrics(
            song.Id, "lrclib", db, Storage(storageMode), CancellationToken.None), "retagQueued");
        Assert.Equal(PreferredLyricsSource.Lrclib, song.PreferredLyricsSource);

        void AssertRetag(IResult result, string property)
        {
            Assert.Equal(expected, song.LibraryBuildStatus);
            var body = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
            Assert.Equal(expected == LibraryBuildStatus.Pending, body.GetProperty(property).GetBoolean());
        }
    }

    private sealed class FakeTranscriber(TranscriptionResult result) : ILyricsTranscriptionService
    {
        public bool IsConfigured => true;

        public Task<TranscriptionResult> TranscribeAsync(
            SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null)
            => Task.FromResult(result);

        public Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
            string audioFilePath, double startSeconds, double lengthSeconds, string? lyrics = null, CancellationToken ct = default,
            Func<CancellationToken, Task>? beforeRetry = null)
            => Task.FromResult<IReadOnlyList<TimedWord>>(Array.Empty<TimedWord>());
    }

    private sealed class RefusingTranscriber(TimeSpan retryAfter) : ILyricsTranscriptionService
    {
        public bool IsConfigured => true;

        public Task<TranscriptionResult> TranscribeAsync(
            SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null)
            => throw new TranscriptionRateLimitedException("429 from the provider", retryAfter);

        public Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
            string audioFilePath, double startSeconds, double lengthSeconds, string? lyrics = null, CancellationToken ct = default,
            Func<CancellationToken, Task>? beforeRetry = null)
            => throw new NotSupportedException();
    }

    /// <summary>A transcriber that does something else to the database while the audio is out.</summary>
    private sealed class MeanwhileTranscriber(Func<Task<TranscriptionResult>> transcribe) : ILyricsTranscriptionService
    {
        public bool IsConfigured => true;

        public Task<TranscriptionResult> TranscribeAsync(
            SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null)
            => transcribe();

        public Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
            string audioFilePath, double startSeconds, double lengthSeconds, string? lyrics = null, CancellationToken ct = default,
            Func<CancellationToken, Task>? beforeRetry = null)
            => throw new NotSupportedException();
    }

    private static async Task Meanwhile(MusicHoarderDbContext db, int songId, Action<SongMetadata> change)
    {
        var options = (DbContextOptions<MusicHoarderDbContext>)db.GetService<IDbContextOptions>();
        await using var other = new MusicHoarderDbContext(options);
        change(await other.Songs.SingleAsync(s => s.Id == songId));
        await other.SaveChangesAsync();
    }

    [Fact]
    public async Task an_lrc_published_while_the_audio_was_out_is_not_hidden_behind_the_older_alignment()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        song.SyncedLyrics = null;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new MeanwhileTranscriber(async () =>
        {
            await Meanwhile(db, song.Id, s => s.SetOfficialLyricsText(
                "[00:01.50]official line one\n[00:05.50]official line two", s.PlainLyrics));
            return new TranscriptionResult(
                "[00:02.10]official line one\n[00:06.40]official line two",
                "official line one\nofficial line two",
                "whisper-1",
                AlignedToReference: true);
        });

        await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal("[00:01.50]official line one\n[00:05.50]official line two", saved.DisplaySyncedLyrics);
        Assert.Equal("[00:01.50]official line one\n[00:05.50]official line two", saved.EffectiveSyncedLyrics);
    }

    [Fact]
    public async Task a_failed_request_does_not_mark_failed_a_transcription_another_run_stored_meanwhile()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new MeanwhileTranscriber(async () =>
        {
            await Meanwhile(db, song.Id, s => s.ApplyTranscriptionResult("[00:02.00]official line one", "official line one", "whisper-1"));
            throw new HttpRequestException("provider error");
        });

        var response = await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        Assert.Equal(StatusCodes.Status502BadGateway, (response as IStatusCodeHttpResult)?.StatusCode);
        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(TranscriptionStatus.Completed, saved.TranscriptionStatus);
    }

    [Fact]
    public async Task a_failed_request_records_nothing_against_words_that_arrived_meanwhile()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        song.SyncedLyrics = null;
        song.PlainLyrics = null;
        song.LyricsStatus = LyricsStatus.NotFound;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new MeanwhileTranscriber(async () =>
        {
            await Meanwhile(db, song.Id, s => s.TryApplyLyricsUpgrade(null, "official words", instrumental: false));
            throw new HttpRequestException("provider error");
        });

        await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        // Nothing recorded, so the AI sync still sees words no transcription was made for.
        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(TranscriptionStatus.NotRequested, saved.TranscriptionStatus);
        Assert.NotEqual(saved.LyricsTextChangedAtUtc, saved.TranscriptionWordsStampUtc);
    }

    /// <summary>A built song with LRCLIB lyrics and a real (stub) file the endpoint can resolve.</summary>
    private SongMetadata NewBuiltSongWithLyrics()
    {
        var path = Path.Combine(_tmpDir.FullName, $"{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(path, [0x00]);
        return new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Fairuz",
            Title = "Li Beirut",
            SyncedLyrics = "[00:01.00]official line one\n[00:05.00]official line two",
            PlainLyrics = "official line one\nofficial line two",
            LyricsStatus = LyricsStatus.Fetched,
            LibraryBuildStatus = LibraryBuildStatus.Done,
            DestinationPath = Path.Combine(_tmpDir.FullName, "dest.mp3"),
        };
    }

    [Fact]
    public async Task a_retimed_resync_becomes_the_default_and_requeues_the_retag()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        // Line one heard 1.1 s after the LRC puts it; line two not heard, so it keeps the aligner's 6.40.
        var transcriber = new FakeTranscriber(Resync(
            LineTimingVerdict.Retimed, ("official line one", 1.0, 2.1), ("official line two", 5.0, null)));

        var result = await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(PreferredLyricsSource.Transcribed, saved.PreferredLyricsSource);
        // Players and files get every line: the heard one at its heard time, the other at the aligner's.
        Assert.Equal("[00:02.10]official line one\n[00:06.40]official line two", saved.DisplaySyncedLyrics);
        Assert.Equal("[00:02.10]official line one\n[00:06.40]official line two", saved.EffectiveSyncedLyrics);
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
        Assert.Equal(saved.DestinationPath, saved.PreviousDestinationPath);
        // The app's viewer gets only the heard line timed.
        var body = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(
            "[mh:untimed-lines]\n[00:02.10]official line one\nofficial line two",
            body.GetProperty("LineTimedSynced").GetString());
    }

    [Fact]
    public async Task a_resync_that_heard_the_lrc_in_place_leaves_it_shown_and_marks_it_ok()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new FakeTranscriber(Resync(
            LineTimingVerdict.Confirmed, ("official line one", 1.0, 1.0), ("official line two", 5.0, 5.0)));

        await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(PreferredLyricsSource.Lrclib, saved.PreferredLyricsSource);
        Assert.Equal("[00:01.00]official line one\n[00:05.00]official line two", saved.EffectiveSyncedLyrics);
        Assert.Equal(LibraryBuildStatus.Done, saved.LibraryBuildStatus);
        // The compare view still offers the AI version.
        Assert.Equal("[00:02.10]official line one\n[00:06.40]official line two", saved.TranscribedSyncedLyrics);
        Assert.Equal(LyricsSyncStatus.Ok, saved.LyricsSyncStatus);
    }

    [Fact]
    public async Task a_resync_that_heard_too_little_is_still_shown_as_before()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new FakeTranscriber(Resync(
            LineTimingVerdict.Insufficient, ("official line one", 1.0, null), ("official line two", 5.0, null)));

        await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(PreferredLyricsSource.Transcribed, saved.PreferredLyricsSource);
        Assert.Equal("[00:02.10]official line one\n[00:06.40]official line two", saved.EffectiveSyncedLyrics);
    }

    [Fact]
    public async Task a_confirmed_resync_takes_back_an_older_resync_shown_over_the_lrc()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        song.ApplyTranscriptionResult(
            "[00:02.00]official line one\n[00:07.00]official line two", song.PlainLyrics, "whisper-old", alignedToReference: true);
        song.PreferredLyricsSource = PreferredLyricsSource.Transcribed;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new FakeTranscriber(Resync(
            LineTimingVerdict.Confirmed, ("official line one", 1.0, 1.0), ("official line two", 5.0, 5.0)));

        await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(PreferredLyricsSource.Lrclib, saved.PreferredLyricsSource);
        Assert.Equal("[00:01.00]official line one\n[00:05.00]official line two", saved.EffectiveSyncedLyrics);
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
    }

    /// <summary>A re-sync of the official two lines, with what the line timer made of them.</summary>
    private static TranscriptionResult Resync(
        LineTimingVerdict verdict, params (string Text, double Provider, double? Heard)[] lines)
        => new(
            "[00:02.10]official line one\n[00:06.40]official line two",
            "official line one\nofficial line two",
            "whisper-1",
            AlignedToReference: true,
            LineTiming: new LyricsLineTiming(
                verdict,
                lines.Select(l => new TimedLyricLine(l.Text, l.Provider, l.Heard, l.Heard is null ? 0 : 3, l.Heard is null ? 0 : 3, 3)).ToList()));

    [Fact]
    public async Task transcription_without_reference_lyrics_never_replaces_the_curated_version()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        // No official text was available, so these are the model's own (possibly misheard) words.
        var transcriber = new FakeTranscriber(new TranscriptionResult(
            "[00:02.10]officious lion won",
            "officious lion won",
            "whisper-1",
            AlignedToReference: false));

        await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(PreferredLyricsSource.Lrclib, saved.PreferredLyricsSource);
        Assert.Equal(song.SyncedLyrics, saved.DisplaySyncedLyrics);
        // Nothing the file embeds changed, so the built destination is left alone.
        Assert.Equal(LibraryBuildStatus.Done, saved.LibraryBuildStatus);
        // ...but the candidate is stored for the compare view.
        Assert.Equal("[00:02.10]officious lion won", saved.TranscribedSyncedLyrics);
    }

    [Fact]
    public async Task promotion_is_skipped_when_the_user_already_chose_the_transcription()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        song.PreferredLyricsSource = PreferredLyricsSource.Transcribed;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new FakeTranscriber(Resync(
            LineTimingVerdict.Retimed, ("official line one", 1.0, 2.1), ("official line two", 5.0, 6.1)));

        await SongsEndpoints.TranscribeLyrics(song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(PreferredLyricsSource.Transcribed, saved.PreferredLyricsSource);
        // Already the default — the re-tag still fires because the embedded lyrics changed.
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
    }

    [Fact]
    public async Task a_refused_transcription_says_when_to_retry_and_is_not_recorded_as_failed()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.TranscribeLyrics(
            song.Id, db, new RefusingTranscriber(TimeSpan.FromMinutes(8)), TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);

        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var body = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(
            "The transcription quota is used up for now. Try again in about 8 minutes.",
            body.GetProperty("message").GetString());
        Assert.Equal(480, body.GetProperty("retryAfterSeconds").GetInt32());

        var saved = await db.Songs.AsNoTracking().FirstAsync(s => s.Id == song.Id);
        Assert.Equal(TranscriptionStatus.NotRequested, saved.TranscriptionStatus);
        Assert.Empty(await db.TranscriptionAudioSpends.ToListAsync());
    }

    [Fact]
    public async Task transcribe_and_translate_reject_another_accounts_song_without_spending()
    {
        await using var db = NewContext();
        var song = NewBuiltSongWithLyrics();
        song.OwnerUserId = MusicHoarder.Api.Tests.Auth.TestUsers.FriendId;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var transcriber = new FakeTranscriber(new TranscriptionResult(
            "[00:01.00]line", "line", "whisper-1", AlignedToReference: true));
        var transcribeResult = await SongsEndpoints.TranscribeLyrics(
            song.Id, db, transcriber, TestBudget.Over(db), Storage(StorageMode.Folders), CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<IStatusCodeHttpResult>(transcribeResult).StatusCode);
        Assert.Empty(await db.TranscriptionAudioSpends.ToListAsync());

        var translator = new FakeTranslator();
        var translateResult = await SongsEndpoints.TranslateLyrics(
            song.Id, db, translator, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<IStatusCodeHttpResult>(translateResult).StatusCode);
        Assert.Equal(0, translator.Calls);

        // Free timing check still runs, while the paid AI probe branch is never entered for a non-owner song.
        song.SyncedLyrics = "[05:00.00]way past song end";
        song.DurationSeconds = 10;
        await db.SaveChangesAsync();
        var verifyResult = await SongsEndpoints.VerifyLyricsTiming(
            song.Id, db, probe: null!, new MutableOptionsMonitor<MusicHoarder.Api.Options.LyricsTimingOptions>(new MusicHoarder.Api.Options.LyricsTimingOptions { EnableAiProbe = true }), CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(verifyResult).StatusCode);
        var verifyBody = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(verifyResult).Value);
        Assert.False(verifyBody.GetProperty("UsedAi").GetBoolean());
    }

    private sealed class FakeTranslator : ILyricsTranslationService
    {
        public bool IsConfigured => true;
        public int Calls { get; private set; }
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<LyricsTranslationResult> TranslateAsync(string? synced, string? plain, string? artist, string? title, CancellationToken ct = default)
        {
            Calls++;
            throw new InvalidOperationException("must not be called for non-owner songs");
        }
    }
}
