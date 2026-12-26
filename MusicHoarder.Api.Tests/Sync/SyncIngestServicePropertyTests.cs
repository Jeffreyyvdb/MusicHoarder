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

    private static readonly Gen<string> PeerExtension = Gen.OneOf(
        Gen.OneOf(".flac", "flac", ".MP3", ".opus", ".exe", ".flac/../../x", "/../../../planted", "..", "."),
        Gen.String[Gen.OneOf('.', '/', '\\', 'f', 'l', 'a', 'c', 'm', 'p', '3', ' '), 0, 10]);

    [Fact]
    [Trait("Regression", "59d38f7a")]
    public void An_accepted_peer_extension_is_one_dotted_segment_from_the_supported_audio_set() =>
        PeerExtension.Sample(raw =>
        {
            if (SyncIngestService.NormalizeExtension(raw) is not { } ext)
                return;
            Assert.Matches("^\\.[a-z0-9]+$", ext);
            Assert.Contains(ext, MusicHoarder.Api.Scanner.IndexService.SupportedExtensions);
        });

    [Fact]
    [Trait("Regression", "59d38f7a")]
    public Task A_sync_upload_never_writes_outside_the_synced_directory() =>
        Gen.Select(PeerExtension, Gen.String[Gen.OneOf('.', '/', 'a', ' '), 0, 4], Gen.String[Gen.OneOf('.', '/', 'x'), 0, 4])
            .SampleAsync(async (extension, artist, fileName) =>
            {
                var baseDir = Path.Combine(Path.GetTempPath(), $"mh-sync-prop-{Guid.NewGuid():N}");
                var synced = Path.Combine(baseDir, "lib", "synced");
                Directory.CreateDirectory(synced);
                try
                {
                    await using var db = CreateDb();
                    var service = new SyncIngestService(
                        db, new OwnerLookupService(), new JobManager(),
                        new StaticOptionsMonitor<SyncOptions>(new SyncOptions
                        {
                            Mode = SyncMode.Receive,
                            ApiKey = new string('k', 40),
                            SyncedSourceDirectory = synced,
                            DurationToleranceMs = 3000,
                        }),
                        NullLogger<SyncIngestService>.Instance);

                    try
                    {
                        await service.IngestAsync(Upload(extension, artist, fileName), new MemoryStream(new byte[32]), default);
                    }
                    catch (InvalidDataException) { }

                    var outside = Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories)
                        .Where(f => !f.StartsWith(synced + Path.DirectorySeparatorChar, StringComparison.Ordinal));
                    Assert.Empty(outside);
                    foreach (var song in db.Songs)
                        Assert.StartsWith(synced + Path.DirectorySeparatorChar, Path.GetFullPath(song.SourcePath), StringComparison.Ordinal);
                }
                finally
                {
                    Directory.Delete(baseDir, recursive: true);
                }
            }, iter: 60);

    private static SyncTrackPayload Upload(string extension, string albumArtist, string fileName) => new(
        FileName: fileName, Extension: extension, FileSizeBytes: 32, Bitrate: 900,
        DurationSeconds: 200, DurationMs: 200_000, Fingerprint: "FP-sync-upload",
        Isrc: null, MusicBrainzId: null, MusicBrainzReleaseId: null, MusicBrainzReleaseGroupId: null,
        SpotifyId: null, AcoustIdTrackId: null, LrclibId: null,
        Artist: albumArtist, AlbumArtist: albumArtist, Album: "Album", Title: "Title",
        Year: 2020, TrackNumber: 1, DiscNumber: 1, TotalDiscs: 1, TotalTracks: 1,
        Artists: albumArtist, ArtistMusicBrainzIds: null, AlbumArtistMusicBrainzId: null,
        IsCompilation: false, ReleaseTypePrimary: "album", ReleaseTypes: "album",
        IsUnreleased: false, MatchedBy: "consensus", MatchConfidence: 0.97,
        PlainLyrics: null, SyncedLyrics: null, IsInstrumental: false,
        LyricsStatus: LyricsStatus.NotFetched, LikedAtUtc: null,
        AcquisitionIntent: SongAcquisitionIntent.Explicit);
}
