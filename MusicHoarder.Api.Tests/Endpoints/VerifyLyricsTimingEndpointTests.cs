using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Enrichment;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// The "verify timing" button answers Ok only when the audio was heard. The free checks alone can say an LRC
/// is wrong, never that it is right, so without a listen the answer is Plausible, and a verdict a probe
/// already heard is not traded for it.
/// </summary>
public class VerifyLyricsTimingEndpointTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-verify-timing-test-");

    public void Dispose()
    {
        try { _tmpDir.Delete(recursive: true); }
        catch { /* best-effort */ }
        GC.SuppressFinalize(this);
    }

    private static readonly string Lrc = string.Join(
        '\n', Enumerable.Range(0, 10).Select(i => $"[00:{10 + (i * 5):00}.00]line {i} words here"));

    [Fact]
    public async Task without_a_listen_a_passing_lrc_is_plausible_not_ok()
    {
        await using var db = NewContext();
        var song = AddSong(db);
        await db.SaveChangesAsync();

        var body = await VerifyAsync(db, song, probeOn: false);

        Assert.Equal("Plausible", body.GetProperty("LyricsSyncStatus").GetString());
        Assert.False(body.GetProperty("UsedAi").GetBoolean());
        Assert.Equal(LyricsSyncStatus.Plausible, (await db.Songs.AsNoTracking().SingleAsync()).LyricsSyncStatus);
    }

    [Fact]
    public async Task a_passing_lrc_is_still_heard_when_the_probe_can_run()
    {
        await using var db = NewContext();
        var song = AddSong(db);
        await db.SaveChangesAsync();
        var transcriber = new SilentTranscriber();

        var body = await VerifyAsync(db, song, probeOn: true, transcriber);

        Assert.True(body.GetProperty("UsedAi").GetBoolean());
        Assert.Equal(1, transcriber.ClipCalls);
        Assert.Equal(1, (await db.Songs.AsNoTracking().SingleAsync()).LyricsSyncProbeAttempts);
    }

    [Fact]
    public async Task a_probe_that_stops_before_listening_is_not_counted_as_heard()
    {
        // The free checks count the blank stamp as a line; the probe drops it, has too few lines to listen to,
        // and comes back without spending anything.
        await using var db = NewContext();
        var song = AddSong(db);
        song.SyncedLyrics = "[00:05.00]line 0 words here\n[00:15.00]line 1 words here\n[00:25.00]line 2 words here\n[00:35.00]";
        await db.SaveChangesAsync();
        var transcriber = new SilentTranscriber();

        var body = await VerifyAsync(db, song, probeOn: true, transcriber);

        Assert.False(body.GetProperty("UsedAi").GetBoolean());
        Assert.Equal(0, transcriber.ClipCalls);
        var saved = await db.Songs.AsNoTracking().SingleAsync();
        Assert.Equal(LyricsSyncStatus.Plausible, saved.LyricsSyncStatus);
        Assert.Equal(0, saved.LyricsSyncProbeAttempts);
    }

    [Theory]
    [InlineData(LyricsSyncStatus.Ok, 1)]
    [InlineData(LyricsSyncStatus.Suspect, 2)]
    [InlineData(LyricsSyncStatus.Corrected, 0)]
    public async Task without_a_listen_a_heard_verdict_is_not_replaced_by_plausible(LyricsSyncStatus heard, int probeAttempts)
    {
        await using var db = NewContext();
        var song = AddSong(db);
        song.LyricsSyncStatus = heard;
        song.LyricsSyncProbeAttempts = probeAttempts;
        await db.SaveChangesAsync();

        var body = await VerifyAsync(db, song, probeOn: false);

        Assert.Equal(heard.ToString(), body.GetProperty("LyricsSyncStatus").GetString());
        Assert.Equal(heard, (await db.Songs.AsNoTracking().SingleAsync()).LyricsSyncStatus);
    }

    [Theory]
    [InlineData(LyricsSyncStatus.Ok, 1)]
    [InlineData(LyricsSyncStatus.Unverifiable, 1)]
    [InlineData(LyricsSyncStatus.Corrected, 0)]
    public async Task without_a_listen_a_heard_verdict_is_not_replaced_by_a_free_suspect(LyricsSyncStatus heard, int probeAttempts)
    {
        // Lines run past the end of the track, so the free checks alone say Suspect. The audio already settled
        // these lines; arithmetic must not undo that, nor queue a probed row for a paid re-sync.
        await using var db = NewContext();
        var song = AddSong(db);
        song.DurationSeconds = 30;
        song.LyricsSyncStatus = heard;
        song.LyricsSyncProbeAttempts = probeAttempts;
        await db.SaveChangesAsync();
        Assert.Equal(LyricsSyncStatus.Suspect, LyricsTimingValidator.Check(song).Status);

        var body = await VerifyAsync(db, song, probeOn: false);

        Assert.Equal(heard.ToString(), body.GetProperty("LyricsSyncStatus").GetString());
        Assert.Equal(heard, (await db.Songs.AsNoTracking().SingleAsync()).LyricsSyncStatus);
    }

    [Fact]
    public async Task a_repair_kept_without_a_listen_is_not_reported_as_new()
    {
        await using var db = NewContext();
        var song = AddSong(db);
        song.LyricsSyncStatus = LyricsSyncStatus.Corrected;
        await db.SaveChangesAsync();

        var body = await VerifyAsync(db, song, probeOn: false);

        Assert.Equal("Corrected", body.GetProperty("LyricsSyncStatus").GetString());
        Assert.False(body.GetProperty("Repaired").GetBoolean());
    }

    private static async Task<JsonElement> VerifyAsync(
        MusicHoarderDbContext db, SongMetadata song, bool probeOn, ILyricsTranscriptionService? transcriber = null)
    {
        var options = new StaticOptionsMonitor<LyricsTimingOptions>(new LyricsTimingOptions { EnableAiProbe = probeOn });
        var probe = new LyricsTimingProbe(
            transcriber ?? new SilentTranscriber(), TestBudget.Over(db), options, NullLogger<LyricsTimingProbe>.Instance);
        var result = await SongsEndpoints.VerifyLyricsTiming(song.Id, db, probe, options, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        return JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
    }

    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private SongMetadata AddSong(MusicHoarderDbContext db)
    {
        var path = Path.Combine(_tmpDir.FullName, $"{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(path, [0x00]);
        var song = new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            Title = "Song",
            DurationSeconds = 70,
            SyncedLyrics = Lrc,
            PlainLyrics = "line 0 words here",
            LyricsStatus = LyricsStatus.Fetched,
        };
        db.Songs.Add(song);
        return song;
    }

    /// <summary>Hears no words in any window, so a probe that runs comes back Unverifiable.</summary>
    private sealed class SilentTranscriber : ILyricsTranscriptionService
    {
        public int ClipCalls { get; private set; }

        public bool IsConfigured => true;

        public Task<TranscriptionResult> TranscribeAsync(
            SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null)
            => throw new InvalidOperationException("the timing check never transcribes a whole song");

        public Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
            string audioFilePath, double startSeconds, double lengthSeconds, string? promptText = null, CancellationToken ct = default,
            Func<CancellationToken, Task>? beforeRetry = null)
        {
            ClipCalls++;
            return Task.FromResult<IReadOnlyList<TimedWord>>([]);
        }
    }
}
