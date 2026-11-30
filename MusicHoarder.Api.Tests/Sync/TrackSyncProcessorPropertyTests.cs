using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Sync;

public class TrackSyncProcessorPropertyTests
{
    private enum Remote { AlreadyHasIt, Missing, Unreachable }

    [Fact]
    [Trait("Regression", "#320")]
    public void A_song_pushed_any_number_of_times_from_a_background_scope_keeps_exactly_one_outbox_row()
    {
        Gen.Select(Gen.Enum<Remote>(), Gen.Bool).Array[1, 6].Sample(runs =>
        {
            var file = Path.Combine(Path.GetTempPath(), $"mh-syncprop-{Guid.NewGuid():N}.opus");
            File.WriteAllBytes(file, new byte[32]);
            try
            {
                var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                    .Options;
                using (var seed = new MusicHoarderDbContext(options))
                {
                    seed.Songs.Add(Song(file));
                    seed.SaveChanges();
                }

                foreach (var (remote, liked) in runs)
                {
                    using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(user: null));
                    var song = db.Songs.IgnoreQueryFilters().Single();
                    song.LikedAtUtc = liked ? DateTime.UtcNow : null;
                    db.SaveChanges();

                    new TrackSyncProcessor(db, new FakeRemote(remote), new OwnerLookupService(),
                            new StaticOptionsMonitor(), NullLogger<TrackSyncProcessor>.Instance)
                        .ProcessSongAsync(1, default).GetAwaiter().GetResult();

                    using var verify = new MusicHoarderDbContext(options);
                    Assert.Equal(1, verify.TrackSyncStates.IgnoreQueryFilters().Count(s => s.SongId == 1));
                }
            }
            finally
            {
                File.Delete(file);
            }
        });
    }

    private static SongMetadata Song(string file)
    {
        var song = new SongMetadata
        {
            Id = 1,
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = file,
            FileSizeBytes = 32,
            FileName = Path.GetFileName(file),
            Extension = ".opus",
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Fingerprint = "FP",
            Bitrate = 128,
            DurationMs = 200_000,
            DurationSeconds = 200,
            Artist = "Artist",
            Title = "Song",
            EnrichmentStatus = EnrichmentStatus.Matched,
        };
        song.MarkBuildDone(file);
        return song;
    }

    private sealed class FakeRemote(Remote remote) : ISyncPushClient
    {
        public Task<SyncCheckResponse?> CheckAsync(SyncCheckRequest request, CancellationToken ct) => remote switch
        {
            Remote.AlreadyHasIt => Task.FromResult<SyncCheckResponse?>(new(SyncVerdict.PresentSameOrBetter, 7, 100, "fingerprint")),
            Remote.Missing => Task.FromResult<SyncCheckResponse?>(new(SyncVerdict.NotPresent, null, null, null)),
            _ => throw new HttpRequestException("remote down"),
        };

        public Task<SyncUploadResponse?> UploadAsync(SyncTrackPayload payload, string filePath, CancellationToken ct)
            => Task.FromResult<SyncUploadResponse?>(new(SyncUploadOutcome.Created, 7, 100));

        public Task<SyncLikeResponse?> PushLikeAsync(SyncLikeRequest request, CancellationToken ct)
            => Task.FromResult<SyncLikeResponse?>(new SyncLikeResponse(Matched: true, SongId: 7));
    }

    private sealed class StaticOptionsMonitor : IOptionsMonitor<SyncOptions>
    {
        public SyncOptions CurrentValue { get; } = new()
        {
            Mode = SyncMode.Push,
            ApiKey = new string('k', 40),
            RemoteBaseUrl = "https://public.example",
            MaxAttempts = 8,
            RetryBaseDelaySeconds = 30,
        };

        public SyncOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SyncOptions, string?> listener) => null;
    }
}
