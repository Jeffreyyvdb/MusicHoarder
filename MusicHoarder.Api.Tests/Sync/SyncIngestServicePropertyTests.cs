using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Enrichment;

namespace MusicHoarder.Api.Tests.Sync;

public class SyncIngestServicePropertyTests
{
    private enum Rung { Fingerprint, AcoustId, Mbid, Fuzzy }

    private sealed record LocalCopy(bool IsDuplicate, string Extension, int Bitrate);

    private static readonly Gen<LocalCopy> Copy = Gen.Select(
        Gen.Bool, Gen.OneOf(".mp3", ".opus", ".flac"), Gen.OneOf(128, 256, 320, 900),
        (duplicate, extension, bitrate) => new LocalCopy(duplicate, extension, bitrate));

    [Fact]
    [Trait("Regression", "#386")]
    public void A_track_held_only_as_duplicate_flagged_copies_is_reported_present_and_never_re_requested()
    {
        Gen.Select(Gen.Enum<Rung>(), Copy.Array[1, 5], Gen.OneOf(".mp3", ".opus", ".flac"), Gen.OneOf(128, 320, 900))
            .Sample((rung, copies, extension, bitrate) =>
            {
                using var db = CreateDb();
                for (var i = 0; i < copies.Length; i++)
                    db.Songs.Add(Song(i + 1, copies[i]));
                db.SaveChanges();

                var response = Service(db).CheckAsync(Request(rung, extension, bitrate), default).GetAwaiter().GetResult();

                Assert.NotEqual(SyncVerdict.NotPresent, response.Verdict);
                var matched = copies[response.SongId!.Value - 1];
                if (copies.Any(c => !c.IsDuplicate))
                    Assert.False(matched.IsDuplicate);
                else
                    Assert.Equal(SyncVerdict.PresentSameOrBetter, response.Verdict);
            });
    }

    private static SyncCheckRequest Request(Rung rung, string extension, int bitrate) => rung switch
    {
        Rung.Fingerprint => new("FP", null, null, null, null, null, extension, bitrate),
        Rung.AcoustId => new(null, "AC", null, null, null, null, extension, bitrate),
        Rung.Mbid => new(null, null, "MB", null, null, null, extension, bitrate),
        _ => new(null, null, null, "Some Artist", "Some Song", 200_500, extension, bitrate),
    };

    private static SongMetadata Song(int id, LocalCopy copy) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/lib/{id}{copy.Extension}",
        FileName = $"{id}{copy.Extension}",
        Extension = copy.Extension,
        Bitrate = copy.Bitrate,
        FileSizeBytes = 1000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Fingerprint = "FP",
        AcoustIdTrackId = "AC",
        MusicBrainzId = "MB",
        Artist = "Some Artist",
        Title = "Some Song",
        DurationMs = 200_000,
        EnrichmentStatus = EnrichmentStatus.Matched,
        IsDuplicate = copy.IsDuplicate,
        DuplicateOfId = copy.IsDuplicate ? 999 : null,
    };

    private static SyncIngestService Service(MusicHoarderDbContext db) => new(
        db, new OwnerLookupService(), new JobManager(),
        new StaticOptionsMonitor<SyncOptions>(new SyncOptions
        {
            Mode = SyncMode.Receive,
            ApiKey = new string('k', 40),
            SyncedSourceDirectory = "/synced",
            DurationToleranceMs = 3000,
        }),
        NullLogger<SyncIngestService>.Instance);

    private static MusicHoarderDbContext CreateDb() => new(
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private const string SyncedDir = "/synced";

    [Fact]
    [Trait("Regression", "#426")]
    public Task Same_audio_asks_for_a_byte_repair_only_when_no_local_copy_holds_the_offered_bytes() =>
        Gen.Long[1_000, 1_100].Array[1, 5]
            .SelectMany(sizes => Gen.OneOf(Gen.OneOf(sizes), Gen.Long[1_000, 1_100]).Select(offered => (sizes, offered)))
            .SampleAsync(async (localSizes, offeredSize) =>
        {
            await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
            for (var i = 0; i < localSizes.Length; i++)
                db.Songs.Add(LocalSong(i + 1, localSizes[i]));
            await db.SaveChangesAsync();
            var service = new SyncIngestService(
                db, new OwnerLookupService(), new JobManager(),
                new StaticOptionsMonitor<SyncOptions>(new SyncOptions
                {
                    Mode = SyncMode.Receive,
                    ApiKey = new string('k', 40),
                    SyncedSourceDirectory = SyncedDir,
                    DurationToleranceMs = 3000,
                }),
                NullLogger<SyncIngestService>.Instance);

            var check = await service.CheckAsync(
                new SyncCheckRequest("FP1", null, null, null, null, null, ".opus", 128, FileSizeBytes: offeredSize), default);

            var held = localSizes.Contains(offeredSize);
            Assert.Equal(held ? SyncVerdict.PresentSameOrBetter : SyncVerdict.PresentDifferentBytes, check.Verdict);
        });

    private static SongMetadata LocalSong(int id, long size) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"{SyncedDir}/Artist {id}/track [{id:x4}].opus",
        FileSizeBytes = size,
        FileName = $"track [{id:x4}].opus",
        Extension = ".opus",
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Fingerprint = "FP1",
        Artist = "Artist",
        Title = "Song",
        Bitrate = 128,
        EnrichmentStatus = EnrichmentStatus.Matched,
    };
}
