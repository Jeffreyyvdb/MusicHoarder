using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Quality;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Quality;

public class AlbumGradingServiceTests
{
    [Fact]
    public async Task GradeAlbum_Configured_PersistsGrade()
    {
        var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var client = new FakeChatClient(configured: true,
            content: """{"score": 22, "verdict": "wrong", "summary":"Most owned songs don't appear on this album.","issues":[{"code":"owned_tracks_absent","severity":"high"}]}""");
        var service = CreateService(db, client);

        var result = await service.GradeAlbumAsync(albumId, force: false);

        Assert.Equal(GradeOutcome.Graded, result.Outcome);
        Assert.Equal(1, client.CallCount);

        var grade = await db.CanonicalAlbumQualityGrades.SingleAsync();
        Assert.Equal(22, grade.Score);
        Assert.Equal(SongQualityVerdict.Wrong, grade.Verdict);
        Assert.Equal("test/model", grade.Model);
        Assert.Equal(WellKnownUsers.OwnerId, grade.OwnerUserId);
        Assert.NotNull(grade.InputFingerprint);
        Assert.True(grade.OwnedTrackCount > 0);
    }

    [Fact]
    public async Task GradeAlbum_NotConfigured_DoesNotPersist()
    {
        var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var service = CreateService(db, new FakeChatClient(configured: false, content: "{}"));
        var result = await service.GradeAlbumAsync(albumId, force: false);

        Assert.Equal(GradeOutcome.NotConfigured, result.Outcome);
        Assert.False(await db.CanonicalAlbumQualityGrades.AnyAsync());
    }

    [Fact]
    public async Task GradeAlbum_UnchangedDossier_SkipsSecondCall()
    {
        var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var client = new FakeChatClient(configured: true, content: """{"score": 92, "verdict": "excellent"}""");
        var service = CreateService(db, client);

        var first = await service.GradeAlbumAsync(albumId, force: false);
        var second = await service.GradeAlbumAsync(albumId, force: false);

        Assert.Equal(GradeOutcome.Graded, first.Outcome);
        Assert.Equal(GradeOutcome.Skipped, second.Outcome);
        Assert.Equal(1, client.CallCount);
        Assert.Equal(1, await db.CanonicalAlbumQualityGrades.CountAsync());
    }

    [Fact]
    public async Task GradeAlbum_ReplyWithoutAGrade_FailsAndPersistsNothing()
    {
        var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var service = CreateService(db, new FakeChatClient(configured: true, content: AnalysisOnlyReply));
        var result = await service.GradeAlbumAsync(albumId, force: false);

        Assert.Equal(GradeOutcome.Failed, result.Outcome);
        Assert.Equal("bad_response", result.ErrorCode);
        Assert.False(await db.CanonicalAlbumQualityGrades.AnyAsync());
    }

    [Fact]
    public async Task GradeAlbum_LatestIsALegacyBlankGrade_RegradesDespiteUnchangedInput()
    {
        var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var client = new FakeChatClient(configured: true,
            content: """{"score": 92, "verdict": "excellent", "summary": "Same album, two providers agree."}""");
        var service = CreateService(db, client);
        await service.GradeAlbumAsync(albumId, force: false);

        // Rewrite that row (same fingerprint, model and prompt version) into what the old parser
        // stored for an empty reply.
        var stored = await db.CanonicalAlbumQualityGrades.SingleAsync();
        stored.Score = 0;
        stored.Verdict = SongQualityVerdict.Ungradeable;
        stored.Summary = null;
        stored.IssuesJson = null;
        stored.RawResponseJson = "{ }";
        await db.SaveChangesAsync();

        var result = await service.GradeAlbumAsync(albumId, force: false);

        Assert.Equal(GradeOutcome.Graded, result.Outcome);
        Assert.Equal(SongQualityVerdict.Excellent, result.Grade!.Verdict);
        Assert.Equal(2, client.CallCount);
        Assert.Equal(2, await db.CanonicalAlbumQualityGrades.CountAsync()); // the blank row stays as history
    }

    [Fact]
    public async Task GradeAlbum_LatestIsAGenuineSummarylessUngradeable_Skips()
    {
        var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var client = new FakeChatClient(configured: true, content: """{"score": 0, "verdict": "ungradeable"}""");
        var service = CreateService(db, client);

        var first = await service.GradeAlbumAsync(albumId, force: false);
        var second = await service.GradeAlbumAsync(albumId, force: false);

        Assert.Equal(GradeOutcome.Graded, first.Outcome);
        Assert.Equal(SongQualityVerdict.Ungradeable, first.Grade!.Verdict);
        Assert.Equal(GradeOutcome.Skipped, second.Outcome); // the model's real answer is reused
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task GradeAlbum_NotFetched_ReturnsNotFound()
    {
        var db = CreateDb();
        db.CanonicalAlbums.Add(new CanonicalAlbum { Id = 5, ArtistKey = "x", AlbumKey = "y", Status = CanonicalAlbumStatus.NotFound });
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeChatClient(configured: true, content: "{}"));
        var result = await service.GradeAlbumAsync(5, force: false);

        Assert.Equal(GradeOutcome.NotFound, result.Outcome);
    }

    // --- helpers ---

    private const string AnalysisOnlyReply =
        """{"analysis":"We need to grade the canonical album ... Titles line up. Score 92. Let's output. }" }""";

    private static async Task<int> SeedFetchedAlbumWithOwnedSongs(MusicHoarderDbContext db)
    {
        var album = new CanonicalAlbum
        {
            ArtistKey = "daft punk",
            AlbumKey = "discovery",
            DisplayArtist = "Daft Punk",
            DisplayTitle = "Discovery",
            Status = CanonicalAlbumStatus.Fetched,
            ResolvedTrackCount = 2,
            Tracks =
            [
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "One More Time", MusicBrainzRecordingId = "rec-1" },
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 2, Title = "Aerodynamic" },
            ],
        };
        db.CanonicalAlbums.Add(album);
        db.Songs.Add(OwnedSong("/1.mp3", trackNumber: 1, title: "One More Time", mbid: "rec-1"));
        db.Songs.Add(OwnedSong("/2.mp3", trackNumber: 2, title: "Aerodynamic"));
        await db.SaveChangesAsync();
        return album.Id;
    }

    private static SongMetadata OwnedSong(string path, int trackNumber, string title, string? mbid = null) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = path,
        FileName = Path.GetFileName(path),
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        EnrichmentStatus = EnrichmentStatus.Matched,
        AlbumArtist = "Daft Punk",
        Artist = "Daft Punk",
        Album = "Discovery",
        Title = title,
        TrackNumber = trackNumber,
        MusicBrainzId = mbid,
    };

    private static MusicHoarderDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static AlbumGradingService CreateService(MusicHoarderDbContext db, FakeChatClient client)
    {
        var enricher = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
        });
        return new AlbumGradingService(
            new SimpleScopeFactory(db), client, new AlbumGradingDossierFactory(), new StubOwnerLookup(),
            enricher, new TestOptionsMonitor(new QualityGradingOptions { Model = "test/model" }),
            NullLogger<AlbumGradingService>.Instance);
    }

    [Fact]
    public async Task Live_model_change_mid_album_grade_does_not_mislabel_the_persisted_grade()
    {
        await using var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var monitor = new MutableOptionsMonitor<QualityGradingOptions>(new QualityGradingOptions
        {
            BaseUrl = "https://openrouter.ai/api/v1",
            ApiKey = "sk-test",
            Model = "album/model-a",
        });

        string? sentModel = null;
        var chatClient = new OpenAiCompatibleChatClient(
            new HttpClient(new CaptureAlbumModelHandler(m => sentModel = m)),
            monitor,
            NullLogger<OpenAiCompatibleChatClient>.Instance);
        var enricher = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
        });
        var factory = new MutatingAlbumDossierFactory(
            new AlbumGradingDossierFactory(),
            () => monitor.CurrentValue = new QualityGradingOptions
            {
                BaseUrl = "https://openrouter.ai/api/v1",
                ApiKey = "sk-test",
                Model = "album/model-b",
            });

        var svc = new AlbumGradingService(
            new SimpleScopeFactory(db), chatClient, factory, new StubOwnerLookup(),
            enricher, monitor, NullLogger<AlbumGradingService>.Instance);

        var result = await svc.GradeAlbumAsync(albumId);

        Assert.Equal(GradeOutcome.Graded, result.Outcome);
        Assert.Equal("album/model-a", sentModel);
        Assert.Equal("album/model-a", result.Grade!.Model);
    }

    [Fact]
    public async Task BuildDossier_MatchesDiacriticsCyrillicParentheticalsAndPunctuation()
    {
        await using var db = CreateDb();
        var beyonce = new CanonicalAlbum
        {
            ArtistKey = "beyonce",
            AlbumKey = "renaissance",
            DisplayArtist = "Beyoncé",
            DisplayTitle = "RENAISSANCE",
            Status = CanonicalAlbumStatus.Fetched,
            ResolvedTrackCount = 1,
            Tracks = [new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "I'M THAT GIRL" }],
        };
        var korn = new CanonicalAlbum
        {
            ArtistKey = "korn",
            AlbumKey = "follow the leader",
            DisplayArtist = "KoЯn",
            DisplayTitle = "Follow the Leader",
            Status = CanonicalAlbumStatus.Fetched,
            ResolvedTrackCount = 1,
            Tracks = [new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "Freak on a Leash" }],
        };
        var daftPunk = new CanonicalAlbum
        {
            ArtistKey = "daft punk",
            AlbumKey = "random access memories",
            DisplayArtist = "Daft Punk",
            DisplayTitle = "Random Access Memories",
            Status = CanonicalAlbumStatus.Fetched,
            ResolvedTrackCount = 1,
            Tracks = [new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "Get Lucky" }],
        };
        db.CanonicalAlbums.AddRange(beyonce, korn, daftPunk);

        db.Songs.AddRange(
            SongWithAlbum("/beyonce.mp3", albumArtist: "Beyoncé", artist: "Beyoncé", album: "RENAISSANCE", title: "I'M THAT GIRL"),
            SongWithAlbum("/korn.mp3", albumArtist: "KoЯn", artist: "KoЯn", album: "Follow the Leader!", title: "Freak on a Leash"),
            SongWithAlbum("/daft.mp3", albumArtist: "Daft Punk (feat. Pharrell)", artist: "Daft Punk", album: "Random Access Memories [Deluxe Edition]!", title: "Get Lucky"));
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeChatClient(configured: false, content: "{}"));

        var beyonceDossier = await service.BuildDossierAsync(beyonce.Id);
        var kornDossier = await service.BuildDossierAsync(korn.Id);
        var daftDossier = await service.BuildDossierAsync(daftPunk.Id);

        Assert.Equal(["I'M THAT GIRL"], beyonceDossier!.LocalAlbum.OwnedSongs.Select(s => s.Title));
        Assert.Equal(["Freak on a Leash"], kornDossier!.LocalAlbum.OwnedSongs.Select(s => s.Title));
        Assert.Equal(["Get Lucky"], daftDossier!.LocalAlbum.OwnedSongs.Select(s => s.Title));
    }

    [Fact]
    public async Task BuildDossier_UsesAlbumArtistWhenSet_AndFallsBackToArtistWhenNull()
    {
        await using var db = CreateDb();
        var album = new CanonicalAlbum
        {
            ArtistKey = "daft punk",
            AlbumKey = "discovery",
            DisplayArtist = "Daft Punk",
            DisplayTitle = "Discovery",
            Status = CanonicalAlbumStatus.Fetched,
            ResolvedTrackCount = 2,
            Tracks =
            [
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "Fallback Track" },
                new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 2, Title = "AlbumArtist Track" },
            ],
        };
        db.CanonicalAlbums.Add(album);

        db.Songs.AddRange(
            SongWithAlbum("/fallback.mp3", albumArtist: null, artist: "Daft Punk", album: "Discovery", title: "Fallback Track"),
            SongWithAlbum("/explicit.mp3", albumArtist: "Daft Punk", artist: "Featured Guest", album: "Discovery", title: "AlbumArtist Track"),
            SongWithAlbum("/mismatch.mp3", albumArtist: "Other Artist", artist: "Daft Punk", album: "Discovery", title: "Wrong AlbumArtist"));
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeChatClient(configured: false, content: "{}"));
        var dossier = await service.BuildDossierAsync(album.Id);

        Assert.Equal(
            ["AlbumArtist Track", "Fallback Track"],
            dossier!.LocalAlbum.OwnedSongs.Select(s => s.Title!).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task BuildDossier_MetadataEditsUpdatePersistedNormalizedKeys()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;

        int albumAId;
        int albumBId;
        int songId;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var albumA = new CanonicalAlbum
            {
                ArtistKey = "daft punk",
                AlbumKey = "discovery",
                Status = CanonicalAlbumStatus.Fetched,
                ResolvedTrackCount = 1,
                Tracks = [new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "One More Time" }],
            };
            var albumB = new CanonicalAlbum
            {
                ArtistKey = "justice",
                AlbumKey = "cross",
                Status = CanonicalAlbumStatus.Fetched,
                ResolvedTrackCount = 1,
                Tracks = [new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "Genesis" }],
            };
            seed.CanonicalAlbums.AddRange(albumA, albumB);
            var song = SongWithAlbum("/edit.mp3", albumArtist: "Daft Punk", artist: "Daft Punk", album: "Discovery", title: "Track");
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            albumAId = albumA.Id;
            albumBId = albumB.Id;
            songId = song.Id;
        }

        // Edit AlbumArtist + Album to Justice / Cross
        await using (var edit = new MusicHoarderDbContext(options))
        {
            var song = await edit.Songs.SingleAsync(s => s.Id == songId);
            song.AlbumArtist = "Justice";
            song.Album = "Cross";
            await edit.SaveChangesAsync();
        }

        await using (var check = new MusicHoarderDbContext(options))
        {
            var service = CreateService(check, new FakeChatClient(configured: false, content: "{}"));
            Assert.Empty((await service.BuildDossierAsync(albumAId))!.LocalAlbum.OwnedSongs);
            Assert.Single((await service.BuildDossierAsync(albumBId))!.LocalAlbum.OwnedSongs);
        }

        // Clear AlbumArtist so Artist ("Daft Punk") becomes the fallback, and restore Album
        await using (var edit2 = new MusicHoarderDbContext(options))
        {
            var song = await edit2.Songs.SingleAsync(s => s.Id == songId);
            song.AlbumArtist = null;
            song.Album = "Discovery";
            await edit2.SaveChangesAsync();
        }

        await using (var check2 = new MusicHoarderDbContext(options))
        {
            var service = CreateService(check2, new FakeChatClient(configured: false, content: "{}"));
            Assert.Single((await service.BuildDossierAsync(albumAId))!.LocalAlbum.OwnedSongs);
            Assert.Empty((await service.BuildDossierAsync(albumBId))!.LocalAlbum.OwnedSongs);
        }
    }

    [Fact]
    public async Task NormalizedArtistKey_ConcurrentSaveWritesBothArtistColumnsWithKey()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;

        int id;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var song = SongWithAlbum("/concurrent.mp3", albumArtist: null, artist: "Original Artist", album: "Discovery", title: "Track");
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            id = song.Id;
        }

        // Context A edits Artist while Context B concurrently sets AlbumArtist.
        // SyncSongPresenceFlags writes Artist, AlbumArtist, and NormalizedArtistKey together
        // so the winning save leaves the stored key consistent with its stored Artist/AlbumArtist.
        await using var ctxA = new MusicHoarderDbContext(options);
        await using var ctxB = new MusicHoarderDbContext(options);

        var rowA = await ctxA.Songs.SingleAsync(s => s.Id == id);
        var rowB = await ctxB.Songs.SingleAsync(s => s.Id == id);

        rowB.AlbumArtist = "Album Artist B";
        await ctxB.SaveChangesAsync();

        rowA.Artist = "Artist A";
        await ctxA.SaveChangesAsync();

        await using var verify = new MusicHoarderDbContext(options);
        var saved = await verify.Songs.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal(TitleNormalizer.NormalizeForSearch(saved.AlbumArtist ?? saved.Artist), saved.NormalizedArtistKey);
    }

    [Fact]
    public async Task BuildDossier_ExcludesUnrelatedDeletedSyntheticUnmatchedAndOtherOwnerSongs()
    {
        await using var db = CreateDb();
        var albumId = await SeedFetchedAlbumWithOwnedSongs(db);

        var deleted = OwnedSong("/deleted.mp3", 3, "Deleted Track");
        deleted.DeletedAtUtc = DateTime.UtcNow;

        var synthetic = OwnedSong("/synthetic.mp3", 4, "Synthetic Track");
        synthetic.IsSynthetic = true;

        var pending = OwnedSong("/pending.mp3", 5, "Pending Track");
        pending.EnrichmentStatus = EnrichmentStatus.Pending;

        var otherOwner = OwnedSong("/other-owner.mp3", 6, "Other Owner Track");
        otherOwner.OwnerUserId = Guid.NewGuid();

        var otherArtist = SongWithAlbum("/other-artist.mp3", "Justice", "Justice", "Discovery", "Other Artist");
        var otherAlbum = SongWithAlbum("/other-album.mp3", "Daft Punk", "Daft Punk", "Homework", "Other Album");

        db.Songs.AddRange(deleted, synthetic, pending, otherOwner, otherArtist, otherAlbum);
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeChatClient(configured: false, content: "{}"));
        var dossier = await service.BuildDossierAsync(albumId);

        Assert.Equal(
            ["Aerodynamic", "One More Time"],
            dossier!.LocalAlbum.OwnedSongs.Select(s => s.Title!).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task StartupBackfill_PagesLegacyNullKeys_IsIdempotent_AndDoesNotTriggerRebuilds()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var interceptor = new RebuildOnMetadataChangeInterceptor(
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/s",
                DestinationDirectory = "/d",
                AutoStartPipeline = true,
            }));

        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(interceptor)
            .Options;

        await using (var seed = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options))
        {
            var legacySongs = new[]
            {
                SongWithAlbum("/legacy/1.mp3", "Beyoncé", "Beyoncé", "RENAISSANCE", "Track 1"),
                SongWithAlbum("/legacy/2.mp3", "KoЯn", "KoЯn", "Follow the Leader", "Track 2"),
                SongWithAlbum("/legacy/3.mp3", null, "Daft Punk (feat. Pharrell)", "Random Access Memories [Deluxe]", "Track 3"),
                SongWithAlbum("/legacy/4.mp3", null, null, null, "Track 4"),
                SongWithAlbum("/legacy/5.mp3", "Justice", "Justice", "Cross", "Track 5"),
            };

            foreach (var song in legacySongs)
            {
                song.LibraryBuildStatus = LibraryBuildStatus.Done;
                song.DestinationPath = $"/d{song.SourcePath}";
                seed.Songs.Add(song);
                seed.Entry(song).Property(s => s.NormalizedArtistKey).CurrentValue = null;
                seed.Entry(song).Property(s => s.NormalizedAlbumKey).CurrentValue = null;
            }
            await seed.SaveChangesAsync();
        }

        await using (var db = new MusicHoarderDbContext(options))
        {
            var firstPass = await SongNormalizedAlbumKeysBackfill.BackfillAsync(db, batchSize: 2);
            Assert.Equal(5, firstPass);

            var secondPass = await SongNormalizedAlbumKeysBackfill.BackfillAsync(db, batchSize: 2);
            Assert.Equal(0, secondPass);
        }

        await using (var verify = new MusicHoarderDbContext(options))
        {
            var songs = await verify.Songs.OrderBy(s => s.SourcePath).ToListAsync();
            Assert.Equal(5, songs.Count);
            Assert.Equal(("beyonce", "renaissance"), (songs[0].NormalizedArtistKey, songs[0].NormalizedAlbumKey));
            Assert.Equal(("korn", "follow the leader"), (songs[1].NormalizedArtistKey, songs[1].NormalizedAlbumKey));
            Assert.Equal(("daft punk", "random access memories"), (songs[2].NormalizedArtistKey, songs[2].NormalizedAlbumKey));
            Assert.Equal((string.Empty, string.Empty), (songs[3].NormalizedArtistKey, songs[3].NormalizedAlbumKey));
            Assert.Equal(("justice", "cross"), (songs[4].NormalizedArtistKey, songs[4].NormalizedAlbumKey));
            Assert.All(songs, s => Assert.Equal(LibraryBuildStatus.Done, s.LibraryBuildStatus));
        }
    }

    [Fact]
    public void QueryOwnedSongs_FiltersByNormalizedKeysInSql()
    {
        using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseNpgsql("Host=unused").Options);
        var album = new CanonicalAlbum { ArtistKey = "daft punk", AlbumKey = "discovery" };

        var sql = AlbumGradingService.QueryOwnedSongs(db, WellKnownUsers.OwnerId, album).ToQueryString();

        Assert.Contains("\"NormalizedArtistKey\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedAlbumKey\" =", sql, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task LoadOwnedSongs_UsesCompositeIndexAndReadsOnlyTargetAlbumRows()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        int albumId;
        await using (var seed = pg.NewContext())
        {
            var album = new CanonicalAlbum
            {
                ArtistKey = "daft punk",
                AlbumKey = "discovery",
                DisplayArtist = "Daft Punk",
                DisplayTitle = "Discovery",
                Status = CanonicalAlbumStatus.Fetched,
                ResolvedTrackCount = 3,
                Tracks =
                [
                    new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 1, Title = "One More Time" },
                    new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 2, Title = "Aerodynamic" },
                    new CanonicalAlbumTrack { DiscNumber = 1, TrackNumber = 3, Title = "Digital Love" },
                ],
            };
            seed.CanonicalAlbums.Add(album);

            var songs = new List<SongMetadata>(2003)
            {
                SongWithAlbum("/target/1.mp3", "Daft Punk", "Daft Punk", "Discovery", "One More Time"),
                SongWithAlbum("/target/2.mp3", "Daft Punk", "Daft Punk", "Discovery", "Aerodynamic"),
                SongWithAlbum("/target/3.mp3", "Daft Punk", "Daft Punk", "Discovery", "Digital Love"),
            };
            for (var i = 0; i < 2000; i++)
            {
                songs.Add(SongWithAlbum(
                    $"/noise/{i}.mp3",
                    $"Noise Artist {i % 100}",
                    $"Noise Artist {i % 100}",
                    $"Noise Album {i % 200}",
                    $"Noise Track {i}"));
            }

            seed.Songs.AddRange(songs);
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
            albumId = album.Id;
        }

        var interceptor = new SqlCaptureInterceptor();
        await using var db = pg.NewContext(null, interceptor);
        var service = CreateService(db, new FakeChatClient(configured: false, content: "{}"));

        var dossier = await service.BuildDossierAsync(albumId);
        Assert.NotNull(dossier);
        Assert.Equal(3, dossier.LocalAlbum.OwnedSongs.Count);

        var songsQuery = Assert.Single(interceptor.Captured, q => q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal));
        Assert.Contains("\"NormalizedArtistKey\"", songsQuery.Sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedAlbumKey\"", songsQuery.Sql, StringComparison.Ordinal);

        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        await using var cmd = explainDb.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + songsQuery.Sql;
        foreach (var (name, value) in songsQuery.Parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        var json = (string)(await cmd.ExecuteScalarAsync())!;
        var (nodeTypes, actualRows) = ParseExplainPlan(json);

        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Equal(3, actualRows);
    }

    private static SongMetadata SongWithAlbum(
        string path, string? albumArtist, string? artist, string? album, string title) => new()
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = EnrichmentStatus.Matched,
            AlbumArtist = albumArtist,
            Artist = artist,
            Album = album,
            Title = title,
        };

    private static (List<string> NodeTypes, long ActualRows) ParseExplainPlan(string explainJson)
    {
        var nodeTypes = new List<string>();
        long actualRows = 0;
        using var doc = JsonDocument.Parse(explainJson);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
            {
                if (plan.TryGetProperty("Actual Rows", out var rows))
                    actualRows = rows.GetInt64();
                Walk(plan, nodeTypes);
            }
        }
        return (nodeTypes, actualRows);

        static void Walk(JsonElement node, List<string> acc)
        {
            if (node.TryGetProperty("Node Type", out var typeProp) && typeProp.GetString() is { } t)
                acc.Add(t);
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                    Walk(child, acc);
            }
        }
    }

    private sealed record CapturedQuery(string Sql, List<(string Name, object? Value)> Parameters);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<CapturedQuery> Captured { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var parameters = new List<(string, object?)>();
            foreach (DbParameter p in command.Parameters)
                parameters.Add((p.ParameterName, p.Value));
            Captured.Add(new CapturedQuery(command.CommandText, parameters));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class MutatingAlbumDossierFactory(IAlbumGradingDossierFactory inner, Action onBuild) : IAlbumGradingDossierFactory
    {
        public AlbumGradingDossier Build(
            CanonicalAlbum album, IReadOnlyList<OwnedSongForGrading> ownedSongs,
            IReadOnlyDictionary<int, SongQualityVerdict> latestSongVerdicts, double titleThreshold)
        {
            var dossier = inner.Build(album, ownedSongs, latestSongVerdicts, titleThreshold);
            onBuild();
            return dossier;
        }
    }

    private sealed class CaptureAlbumModelHandler(Action<string?> onModel) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            onModel(doc.RootElement.GetProperty("model").GetString());
            const string reply = """
            {"choices":[{"message":{"content":"{\"score\":85,\"verdict\":\"Good\",\"summary\":\"Clean\",\"issues\":[]}"},"finish_reason":"stop"}]}
            """;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(reply, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class FakeChatClient(bool configured, string content) : IChatCompletionClient
    {
        public int CallCount { get; private set; }
        public bool IsConfigured => configured;

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(new ChatCompletionResult(content, 100, 50));
        }
    }

    private sealed class StubOwnerLookup : IOwnerLookupService
    {
        public Guid OwnerUserId => WellKnownUsers.OwnerId;
    }

    private sealed class TestOptionsMonitor(QualityGradingOptions value) : IOptionsMonitor<QualityGradingOptions>
    {
        public QualityGradingOptions CurrentValue { get; } = value;
        public QualityGradingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<QualityGradingOptions, string?> listener) => null;
    }

    private sealed class SimpleScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(new Provider(db));
        private sealed class Scope(IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = provider;
            public void Dispose() { }
        }
        private sealed class Provider(MusicHoarderDbContext db) : IServiceProvider
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(MusicHoarderDbContext) ? db : null;
        }
    }
}
