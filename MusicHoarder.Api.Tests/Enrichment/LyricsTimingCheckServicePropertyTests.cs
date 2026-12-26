using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Tests.Enrichment;

public sealed class LyricsTimingCheckServicePropertyTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-timing-sweep-props");

    public void Dispose() => _tmpDir.Delete(recursive: true);

    private static readonly string Lrc = string.Join(
        '\n', Enumerable.Range(0, 10).Select(i => $"[00:{10 + (i * 5):00}.00]line {i} words here"));

    [Fact]
    [Trait("Regression", "#759")]
    public void The_probe_pass_listens_to_the_first_songs_in_its_order_whose_audio_exists()
    {
        Gen.Select(Gen.Bool.Array[1, 8], Gen.Int[1, 3])
            .Sample((missing, batchSize) =>
            {
                using var db = Db();
                var songs = missing.Select((gone, i) => AddSong(db, i + 1, probeAttempts: 0, gone)).ToList();
                db.SaveChanges();
                var transcriber = new ClipRecorder();

                NewService(db, transcriber, new LyricsTimingOptions { SweepBatchSize = batchSize })
                    .RunProbePassAsync(default).GetAwaiter().GetResult();

                var expected = songs.Zip(missing).Where(p => !p.Second).Select(p => p.First)
                    .OrderByDescending(s => s.Id).Take(batchSize).Select(s => s.SourcePath);
                Assert.Equal(expected, transcriber.ClipCalls);
            });
    }

    [Fact]
    [Trait("Regression", "#759")]
    public void The_resync_pass_reaches_past_newer_songs_whose_audio_is_missing()
    {
        Gen.Bool.Array[1, 8]
            .Sample(missing =>
            {
                using var db = Db();
                var songs = missing.Select((gone, i) => AddSong(db, i + 1, probeAttempts: 1, gone)).ToList();
                db.SaveChanges();
                var transcriber = new ClipRecorder();

                NewService(db, transcriber, new LyricsTimingOptions())
                    .RunResyncPassAsync(default).GetAwaiter().GetResult();

                var expected = songs.Zip(missing).Where(p => !p.Second).Select(p => p.First)
                    .OrderByDescending(s => s.Id).Take(3).Select(s => s.SourcePath);
                Assert.Equal(expected, transcriber.FullCalls);
            });
    }

    private static readonly Gen<int?> Duration = Gen.Frequency(
        (1, Gen.Const((int?)null)), (1, Gen.Const((int?)0)), (4, Gen.Int[30, 900].Select(d => (int?)d)));

    [Fact]
    [Trait("Regression", "#746")]
    [Trait("Regression", "#751")]
    public void The_resync_pass_starts_with_the_newest_song_whose_metered_length_fits_the_ceiling()
    {
        Gen.Select(Duration.Array[1, 6], Gen.Int[60, 600])
            .Sample((durations, ceiling) =>
            {
                using var db = Db();
                var songs = durations.Select((d, i) => AddSong(db, i + 1, probeAttempts: 1, fileMissing: false, durationSeconds: d)).ToList();
                db.SaveChanges();
                var transcriber = new ClipRecorder();

                NewService(db, transcriber, new LyricsTimingOptions { AudioSecondsPerHour = ceiling, AudioSecondsPerDay = 100_000 })
                    .RunResyncPassAsync(default).GetAwaiter().GetResult();

                var fitting = songs
                    .Where(s => (s.DurationSeconds > 0 ? s.DurationSeconds.Value : TranscriptionAudioBudget.UnknownDurationSeconds) <= ceiling)
                    .OrderByDescending(s => s.Id)
                    .FirstOrDefault();
                Assert.Equal(fitting?.SourcePath, transcriber.FullCalls.FirstOrDefault());
            });
    }

    private SongMetadata AddSong(MusicHoarderDbContext db, int id, int probeAttempts, bool fileMissing, int? durationSeconds = 120)
    {
        var path = Path.Combine(_tmpDir.FullName, $"{Guid.NewGuid():N}.mp3");
        if (!fileMissing)
            File.WriteAllBytes(path, [0x00]);
        var song = new SongMetadata
        {
            Id = id,
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            Title = $"Song {id}",
            DurationSeconds = durationSeconds,
            LyricsStatus = LyricsStatus.Fetched,
            SyncedLyrics = Lrc,
            PlainLyrics = "line 0 words here\nline 1 words here",
            LyricsSyncStatus = LyricsSyncStatus.Suspect,
            LyricsSyncProbeAttempts = probeAttempts,
            PreferredLyricsSource = PreferredLyricsSource.Lrclib,
            TranscriptionStatus = TranscriptionStatus.NotRequested,
            LibraryBuildStatus = LibraryBuildStatus.Pending,
        };
        db.Songs.Add(song);
        return song;
    }

    private static MusicHoarderDbContext Db() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static LyricsTimingCheckService NewService(MusicHoarderDbContext db, ClipRecorder transcriber, LyricsTimingOptions opts)
    {
        opts.EnableAutoSync ??= true;
        var monitor = new MutableOptionsMonitor<LyricsTimingOptions>(opts);
        var budget = TestBudget.Over(db, opts);
        var probe = new LyricsTimingProbe(transcriber, budget, monitor, NullLogger<LyricsTimingProbe>.Instance);
        var runtimeSettings = new RuntimeSettingsService(
            new FixedScopeFactory(db),
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions { SourceDirectory = "/src", DestinationDirectory = "/dst" }),
            new MutableOptionsMonitor<QualityGradingOptions>(new QualityGradingOptions()),
            monitor);
        return new LyricsTimingCheckService(
            new FixedScopeFactory(db), probe, transcriber, budget, runtimeSettings, monitor,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/src", DestinationDirectory = "/dst" }),
            NullLogger<LyricsTimingCheckService>.Instance);
    }

    private sealed class ClipRecorder : ILyricsTranscriptionService
    {
        public List<string> ClipCalls { get; } = [];
        public List<string> FullCalls { get; } = [];

        public bool IsConfigured => true;

        public Task<TranscriptionResult> TranscribeAsync(
            SongMetadata song, string audioFilePath, CancellationToken ct = default, Func<CancellationToken, Task>? beforeRetry = null)
        {
            FullCalls.Add(audioFilePath);
            return Task.FromResult(new TranscriptionResult(
                "[00:10.00]line 0 words here\n[00:15.00]line 1 words here", "line 0 words here\nline 1 words here",
                "whisper-test", AlignedToReference: true));
        }

        public Task<IReadOnlyList<TimedWord>> TranscribeClipAsync(
            string audioFilePath, double startSeconds, double lengthSeconds, string? lyrics = null, CancellationToken ct = default,
            Func<CancellationToken, Task>? beforeRetry = null)
        {
            ClipCalls.Add(audioFilePath);
            return Task.FromResult<IReadOnlyList<TimedWord>>([]);
        }
    }
}
