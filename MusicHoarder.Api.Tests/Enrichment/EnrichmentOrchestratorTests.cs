using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class EnrichmentOrchestratorTests
{
    [Fact]
    public async Task ProcessSong_AcoustIdSolo_CleanUnambiguousMatch_SetsMatched()
    {
        // A clean, unambiguous fingerprint match is acoustically authoritative: once it's the only
        // enabled provider (and has had its turn) it may stand alone rather than rotting in review.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Juice WRLD", title: "Lucid Dreams");
        await db.SaveChangesAsync();

        var acoustId = new StubAcoustIdService(_ => Task.FromResult<AcoustIdMatch?>(
            new AcoustIdMatch("mb-123", "acoust-123", "Lucid Dreams", "Juice WRLD", "Juice WRLD", 0.95f, 240_000)));
        var orchestrator = CreateOrchestrator(db, acoustId);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal("AcoustID", updated.MatchedBy);
        Assert.Equal("mb-123", updated.MusicBrainzId);
        var attempt = Assert.Single(updated.ProviderAttempts);
        Assert.Equal(ProviderAttemptStatus.Matched, attempt.Status);
        Assert.NotNull(attempt.MatchedDataJson);
    }

    /// <summary>
    /// A song on a stored file that another account's song already plays: what is asked again, for each way
    /// the two can differ. The defaults agree in every way.
    /// </summary>
    public static TheoryData<string, StorageMode, Action<SongMetadata, SongMetadata>, bool> SongsOnOneFile => new()
    {
        { "same file and names", StorageMode.Hosted, (_, _) => { }, false },
        { "the first song was edited by its owner", StorageMode.Hosted, (first, _) =>
        {
            first.CaptureOriginalMetadata();
            (first.Title, first.Artist) = ("My own title", "My own artist");
        }, false },
        { "folder storage", StorageMode.Folders, (_, _) => { }, true },
        { "another file", StorageMode.Hosted, (_, second) => second.AudioAssetId = 8, true },
        { "another version by name", StorageMode.Hosted, (_, second) => second.Title += " (Live)", true },
        { "another artist by name", StorageMode.Hosted, (_, second) => second.Artist = "Somebody Else", true },
        { "another album by name", StorageMode.Hosted, (_, second) => second.Album = "Another Album", true },
        { "the second song was renamed since it arrived", StorageMode.Hosted, (_, second) =>
        {
            second.CaptureOriginalMetadata();
            second.Title = "Corrected title";
        }, true },
        { "the first song is the demo account's", StorageMode.Hosted, (first, _) => first.OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.DemoId, true },
        { "the second song is the demo account's", StorageMode.Hosted, (_, second) => second.OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.DemoId, true },
        { "the first song was removed", StorageMode.Hosted, (first, _) => first.SoftDelete(), true },
    };

    [Theory]
    [MemberData(nameof(SongsOnOneFile))]
    public async Task ProcessSong_WhenAnotherSongPlaysTheSameStoredFile_TakesOverItsProviderAnswers(
        string because, StorageMode mode, Action<SongMetadata, SongMetadata> change, bool asksAgain)
    {
        await using var db = CreateDb();
        var (first, second) = (AddPendingSong(db), AddPendingSong(db));
        second.OwnerUserId = Guid.NewGuid();
        first.AudioAssetId = second.AudioAssetId = 7;
        await db.SaveChangesAsync();
        var calls = 0;
        var orchestrator = CreateOrchestratorWithProviders(db, EchoingProviders(() => calls++), StorageOptions(mode));
        await orchestrator.ProcessSongAsync(first.Id);
        change(first, second);
        await db.SaveChangesAsync();

        var outcome = await orchestrator.ProcessSongAsync(second.Id);

        Assert.True((asksAgain ? 4 : 2) == calls, $"{because}: {calls} call(s)");
        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal("mb-1", second.MusicBrainzId);
        Assert.NotEqual("My own title", second.Title);
        Assert.NotEqual("My own artist", second.Artist);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessSong_WhenTheOtherSongWasAskedForWithItsOwnersNames_AsksForItself(bool merged)
    {
        await using var db = CreateDb();
        var (first, second) = (AddPendingSong(db), AddPendingSong(db));
        second.OwnerUserId = Guid.NewGuid();
        first.AudioAssetId = second.AudioAssetId = 7;
        first.CaptureOriginalMetadata();
        await db.SaveChangesAsync();
        if (merged)
        {
            first.Album = "My own album";
            SongChangeAudit.Record(
                db, SongChangeAudit.AlbumMerge, DateTime.UtcNow, first.Id, nameof(SongMetadata.Album), second.Album, first.Album);
        }
        else
        {
            first.Title = "My own title";
        }
        await db.SaveChangesAsync();
        var calls = 0;
        var orchestrator = CreateOrchestratorWithProviders(db, EchoingProviders(() => calls++), StorageOptions(StorageMode.Hosted));
        await orchestrator.ProcessSongAsync(first.Id);

        await orchestrator.ProcessSongAsync(second.Id);

        Assert.Equal(4, calls);
        Assert.NotEqual("My own title", second.Title);
        Assert.NotEqual("My own album", second.Album);
    }

    [Fact]
    public async Task ProcessSong_TakingOverAnAnswer_KeepsItsOwnAlbumArtist()
    {
        await using var db = CreateDb();
        var (first, second) = (AddPendingSong(db), AddPendingSong(db));
        second.OwnerUserId = Guid.NewGuid();
        first.AudioAssetId = second.AudioAssetId = 7;
        (first.AlbumArtist, second.AlbumArtist) = ("My private label", "Artist");
        await db.SaveChangesAsync();
        var calls = 0;
        IEnrichmentProvider[] providers =
        [
            .. new[] { "Deezer", "AppleMusic" }.Select((name, i) => new StubEnrichmentProvider(name, 100 + i, canHandle: _ => true, enrich: song =>
            {
                calls++;
                var artists = MusicHoarder.Api.Enrichment.Providers.CatalogResultArtists.Resolve(song, "Artist");
                return Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                    artists.Artist, artists.AlbumArtist, "Title", null, null,
                    null, null, "sp-1", null, null, name, 0.95, [], EnrichmentStatus.Matched)));
            })),
        ];
        var orchestrator = CreateOrchestratorWithProviders(db, providers, StorageOptions(StorageMode.Hosted));
        await orchestrator.ProcessSongAsync(first.Id);

        await orchestrator.ProcessSongAsync(second.Id);

        Assert.Equal(2, calls);
        Assert.Equal("Artist", second.AlbumArtist);
        Assert.DoesNotContain(second.ProviderAttempts, a => a.MatchedDataJson!.Contains("private"));
    }

    [PostgresFact]
    public async Task ProcessSong_WhenNoUnaskedProvidersRemain_SkipsStoredFileMatchesFind()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        int songId;
        await using (var seed = pg.NewContext())
        {
            var asset = new AudioAsset
            {
                StoragePath = "/store/hosted-skip.flac",
                Sha256 = new string('f', 64),
                Container = "flac",
                SizeBytes = 1024,
                Bitrate = 900,
                DurationMs = 200_000,
                CreatedAtUtc = DateTime.UtcNow,
            };
            seed.AudioAssets.Add(asset);
            await seed.SaveChangesAsync();

            var song = AddPendingSong(seed);
            song.AudioAssetId = asset.Id;
            await seed.SaveChangesAsync();

            // Record existing attempts for every applicable provider so unasked.Count == 0.
            seed.SongProviderAttempts.AddRange(
                new SongProviderAttempt
                {
                    SongId = song.Id,
                    Provider = EnrichmentProvider.AcoustID,
                    Status = ProviderAttemptStatus.NoMatch,
                    AttemptedAtUtc = DateTime.UtcNow,
                    NextRetryAfterUtc = DateTime.UtcNow.AddDays(7),
                },
                new SongProviderAttempt
                {
                    SongId = song.Id,
                    Provider = EnrichmentProvider.Deezer,
                    Status = ProviderAttemptStatus.NoMatch,
                    AttemptedAtUtc = DateTime.UtcNow,
                    NextRetryAfterUtc = DateTime.UtcNow.AddDays(7),
                });
            await seed.SaveChangesAsync();
            songId = song.Id;
        }

        var captured = new List<string>();
        var interceptor = new SqlTextInterceptor(captured);
        await using var db = pg.NewContext(null, interceptor);
        var calls = 0;
        var orchestrator = CreateOrchestratorWithProviders(db, EchoingProviders(() => calls++), StorageOptions(StorageMode.Hosted));

        await orchestrator.ProcessSongAsync(songId);

        Assert.Equal(0, calls);
        // LockFileAsync queries AudioAssets once; FindAsync is skipped so AudioAssets is never queried a second time
        // and no cross-tenant Songs lookup (s."Id" <> ...) is executed.
        Assert.Single(captured, sql => sql.Contains("FROM \"AudioAssets\"", StringComparison.Ordinal));
        Assert.DoesNotContain(captured, sql =>
            sql.Contains("FROM \"Songs\"", StringComparison.Ordinal)
            && sql.Contains("\"SourceReleasedAtUtc\" IS NULL", StringComparison.Ordinal));
    }

    private sealed class SqlTextInterceptor(List<string> captured) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            captured.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>A fingerprint and a name lookup that answer with the names the song has when it is asked for.</summary>
    private static IEnrichmentProvider[] EchoingProviders(Action onCall) =>
    [
        .. new[] { "AcoustID", "Deezer" }.Select((name, i) => new StubEnrichmentProvider(name, 100 + i, canHandle: _ => true, enrich: song =>
        {
            onCall();
            return Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                song.Artist, song.Artist, song.Title, null, null,
                "mb-1", null, null, "acoust-1", null, name, 0.95, [], EnrichmentStatus.Matched, Album: song.Album)));
        })),
    ];

    private static Microsoft.Extensions.Options.IOptions<MusicEnricherOptions> StorageOptions(StorageMode mode)
    {
        var options = CreateOptions();
        options.Value.StorageMode = mode;
        return options;
    }

    [PostgresFact]
    public async Task ProcessSong_TwoSongsOnOneFileAtTheSameTime_AskTheProviderOnce()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int[] ids;
        await using (var db = database.NewContext())
        {
            db.Users.Add(MusicHoarder.Api.Tests.Persistence.DownloadOwnersTests.Account(
                MusicHoarder.Api.Tests.Auth.TestUsers.FriendId, MusicHoarder.Api.Auth.UserRole.Member, MusicHoarder.Api.Auth.Capability.DownloadMusic));
            var (first, second) = (AddPendingSong(db), AddPendingSong(db));
            second.OwnerUserId = MusicHoarder.Api.Tests.Auth.TestUsers.FriendId;
            first.AudioAsset = second.AudioAsset = new AudioAsset
            {
                Sha256 = new string('a', 64), StoragePath = "/store/a.mp3", SizeBytes = 1, Container = "mp3",
            };
            await db.SaveChangesAsync();
            ids = [first.Id, second.Id];
        }
        var calls = 0;
        var provider = new StubEnrichmentProvider("Deezer", 100, canHandle: _ => true, enrich: async _ =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(300);
            return new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null,
                "mb-1", null, null, "acoust-1", null, "Deezer", 0.95, [], EnrichmentStatus.Matched));
        });
        var options = StorageOptions(StorageMode.Hosted);
        var registry = CreateProviderRegistry([provider], options.Value);
        await using var services = new ServiceCollection().AddScoped(_ => database.NewContext()).BuildServiceProvider();
        var orchestrator = new EnrichmentOrchestrator(
            services.GetRequiredService<IServiceScopeFactory>(), [provider], options, TestPipelineMetrics.Create(),
            NullLogger<EnrichmentOrchestrator>.Instance, registry,
            CreateLyricsFetcher(registry, new NoOpLrcLibService(),
                new StubAppleService(_ => Task.FromResult<LyricsResult?>(null)),
                new StubGeniusService(_ => Task.FromResult<LyricsResult?>(null))));

        var outcomes = await Task.WhenAll(ids.Select(id => orchestrator.ProcessSongAsync(id)));

        Assert.Equal([EnrichmentOutcome.Matched, EnrichmentOutcome.Matched], outcomes);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ProcessSong_WhileItFetchesLyrics_LetsTheNextSongOnTheFileGoAhead()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.AudioAssetId = 7;
        await db.SaveChangesAsync();
        var free = false;
        var lyrics = new StubLrcLibService(async fetched =>
        {
            using var giveUp = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var gate = await StoredFileMatches.LockFileAsync(db, fetched, giveUp.Token);
            free = true;
            return null;
        });
        var orchestrator = CreateOrchestratorWithProviders(
            db, EchoingProviders(() => { }), StorageOptions(StorageMode.Hosted), lyrics);

        await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(1, lyrics.CallCount);
        Assert.True(free);
    }

    [Fact]
    public async Task ProcessSong_WhenAnotherSongOnTheFileWasRateLimited_AsksForItself()
    {
        await using var db = CreateDb();
        var (first, second) = (AddPendingSong(db), AddPendingSong(db));
        first.AudioAssetId = second.AudioAssetId = 7;
        await db.SaveChangesAsync();
        var calls = 0;
        var provider = new StubEnrichmentProvider("Deezer", 100, canHandle: _ => true, enrich: _ =>
            Task.FromResult<ProviderOutcome>(++calls == 1 ? new ProviderRateLimited(TimeSpan.FromMinutes(1)) : new ProviderNoMatch()));
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], StorageOptions(StorageMode.Hosted));

        await orchestrator.ProcessSongAsync(first.Id);
        await orchestrator.ProcessSongAsync(second.Id);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ProcessSong_QualityUpgradeProvisionalRow_IsSkippedWithoutRunningProviders()
    {
        // The row a quality upgrade's download is scanned as is hard-deleted by the merge sweep; work
        // started on it wrote rows whose saves failed on the foreign key once it was gone.
        await using var db = CreateDb();
        var target = AddPendingSong(db);
        var provisional = AddPendingSong(db);
        await db.SaveChangesAsync();
        db.UpgradeRequests.Add(new UpgradeRequest
        {
            SongId = target.Id,
            OwnerUserId = target.OwnerUserId,
            Status = UpgradeRequestStatus.AwaitingIngest,
            DownloadedFilePath = provisional.SourcePath,
        });
        await db.SaveChangesAsync();
        var calls = 0;
        var provider = new StubEnrichmentProvider("AcoustID", 100, canHandle: _ => true,
            enrich: _ => { calls++; return Task.FromResult<ProviderOutcome>(new ProviderNoMatch()); });
        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);

        var outcome = await orchestrator.ProcessSongAsync(provisional.Id);

        Assert.Equal(EnrichmentOutcome.Skipped, outcome);
        Assert.Equal(0, calls);
        Assert.Empty(await db.SongProviderAttempts.IgnoreQueryFilters().ToListAsync());

        // The target itself is enriched as usual.
        await orchestrator.ProcessSongAsync(target.Id);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ProcessSong_SongDeletedWhileProvidersRan_IsSkippedNotThrown()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name).Options);
        var song = AddPendingSong(db);
        await db.SaveChangesAsync();
        var provider = new StubEnrichmentProvider("AcoustID", 100, canHandle: _ => true,
            enrich: async _ =>
            {
                // The upgrade merge hard-deletes the row mid-enrichment.
                await using var other = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(name).Options);
                other.Songs.Remove(await other.Songs.IgnoreQueryFilters().SingleAsync());
                await other.SaveChangesAsync();
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Artist", "Artist", "Title", null, null,
                    "mb-1", null, null, "acoust-1", null, "AcoustID", 0.95, [], EnrichmentStatus.Matched));
            });
        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Skipped, outcome);
    }

    [Fact]
    public async Task ProcessSong_AcoustIdSolo_AmbiguousFingerprint_StaysNeedsReview()
    {
        // multiple_candidates means the fingerprint resolved to several recordings — never stand alone.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Juice WRLD", title: "Lucid Dreams");
        await db.SaveChangesAsync();

        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Juice WRLD", "Juice WRLD", "Lucid Dreams", null, null,
                "mb-123", null, null, "acoust-123", null, "AcoustID", 0.95,
                ["multiple_candidates"], EnrichmentStatus.Matched))));
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId]);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.SingleAsync();

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
        Assert.Equal(EnrichmentStatus.NeedsReview, updated.EnrichmentStatus);
        Assert.Null(updated.MusicBrainzId);
    }

    [Fact]
    public async Task ProcessSong_AcoustIdAndSpotifyAgree_SetsMatchedByConsensus()
    {
        // Two independent providers landing on the same identity → Matched, even though
        // neither AcoustID alone nor a borderline Spotify confidence would qualify solo.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Juice WRLD", title: "Lucid Dreams");
        await db.SaveChangesAsync();

        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Juice WRLD", "Juice WRLD", "Lucid Dreams", null, null,
                "mb-123", null, null, "acoust-123", null, "AcoustID", 0.80, [], EnrichmentStatus.Matched))));
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Juice WRLD", "Juice WRLD", "Lucid Dreams", 2018, null,
                null, null, "spotify-xyz", null, "USUM71807062", "SpotifyAPI", 0.74, [], EnrichmentStatus.NeedsReview))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal(2, updated.ProviderAttempts.Count);
        // Winner prefers the name-based provider's richer metadata.
        Assert.Equal("spotify-xyz", updated.SpotifyId);
        Assert.NotNull(updated.MatchConfidence);
    }

    [Fact]
    public async Task ProcessSong_ProviderRateLimited_ButOthersMatch_StillMatched_AndRecordsRateLimitedSince()
    {
        // A rate-limited provider must not stall a song two others already agree on, and the attempt
        // records when the rate-limit began so the deferral window can later expire.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Daft Punk", title: "One More Time");
        await db.SaveChangesAsync();

        var acoustId = new StubEnrichmentProvider("AcoustID", 100, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Daft Punk", "Daft Punk", "One More Time", null, null, "mb-1", null, null, "acoust-1", null,
                "AcoustID", 0.85, [], EnrichmentStatus.Matched))));
        var musicBrainz = new StubEnrichmentProvider("MusicBrainzWeb", 200, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Daft Punk", "Daft Punk", "One More Time", null, null, "mb-1", null, null, null, null,
                "MusicBrainzWeb", 0.9, [], EnrichmentStatus.Matched))));
        var appleMusic = new StubEnrichmentProvider("AppleMusic", 300, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderRateLimited(TimeSpan.FromSeconds(60))));

        var opts = CreateOptions();
        opts.Value.EnableMusicBrainzWebProvider = true;
        opts.Value.EnableAppleMusicProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, musicBrainz, appleMusic], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        var apple = updated.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.AppleMusic);
        Assert.Equal(ProviderAttemptStatus.RateLimited, apple.Status);
        Assert.NotNull(apple.RateLimitedSinceUtc);
    }

    [Fact]
    public async Task ProcessSong_NoMatch_SetsNeedsReviewOrFailed()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Unknown", title: "Unknown Track");
        await db.SaveChangesAsync();

        var acoustId = new StubAcoustIdService(_ => Task.FromResult<AcoustIdMatch?>(null));
        var orchestrator = CreateOrchestrator(db, acoustId);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.True(outcome is EnrichmentOutcome.NeedsReview or EnrichmentOutcome.Failed);
        Assert.True(updated.EnrichmentStatus is EnrichmentStatus.NeedsReview or EnrichmentStatus.Failed);
        Assert.Contains(updated.ProviderAttempts, a =>
            a.Provider == EnrichmentProvider.AcoustID && a.Status == ProviderAttemptStatus.NoMatch);
    }

    [Fact]
    public async Task ProcessSong_ArtistMismatchPenalty_SetsNeedsReview_WithoutOverwritingRow()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Juice WRLD", title: "Lucid Dreams");
        await db.SaveChangesAsync();

        var acoustId = new StubAcoustIdService(_ => Task.FromResult<AcoustIdMatch?>(
            new AcoustIdMatch("mb-456", "acoust-456", "Lucid Dreams", "Stevie Wonder", "Stevie Wonder", 0.90f, 240_000)));
        var orchestrator = CreateOrchestrator(db, acoustId);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
        Assert.NotNull(updated.MatchWarnings);
        Assert.Contains("artist_mismatch", updated.MatchWarnings);

        // Row's user-visible metadata must NOT be overwritten by a NeedsReview-recommended hit.
        // The wrong candidate ("Stevie Wonder") is preserved on the provider attempt for review.
        Assert.Equal("Juice WRLD", updated.Artist);
        Assert.Equal("Lucid Dreams", updated.Title);
        Assert.Null(updated.MusicBrainzId);
        Assert.Null(updated.AcoustIdTrackId);

        var attempt = Assert.Single(updated.ProviderAttempts);
        Assert.Equal(EnrichmentProvider.AcoustID, attempt.Provider);
        Assert.Equal(ProviderAttemptStatus.Matched, attempt.Status);
        Assert.NotNull(attempt.MatchedDataJson);
        var candidate = JsonSerializer.Deserialize<EnrichmentProviderResult>(attempt.MatchedDataJson!);
        Assert.NotNull(candidate);
        Assert.Equal("Stevie Wonder", candidate!.Artist);
        Assert.Equal("mb-456", candidate.MusicBrainzId);
    }

    [Fact]
    public async Task ProcessSong_AcoustIdThrows_RecordsFailedAttempt()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        await db.SaveChangesAsync();

        var acoustId = new StubAcoustIdService(_ =>
            throw new HttpRequestException("connection refused"));
        var orchestrator = CreateOrchestrator(db, acoustId);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.True(outcome is EnrichmentOutcome.Failed or EnrichmentOutcome.NeedsReview);
        Assert.Contains(updated.ProviderAttempts, a =>
            a.Provider == EnrichmentProvider.AcoustID && a.Status == ProviderAttemptStatus.Failed);
    }

    [Fact]
    public async Task ProcessSong_ManuallyApprovedSong_IsSkipped()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.LockManualApproval();
        await db.SaveChangesAsync();

        var called = false;
        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => { called = true; return Task.FromResult<ProviderOutcome>(new ProviderNoMatch()); });

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Skipped, outcome);
        Assert.False(called);
    }

    [Fact]
    public async Task ProcessSong_CooldownExpiredNoMatch_RetriesProvider()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        song.EnrichmentStatus = EnrichmentStatus.NeedsReview;
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow.AddDays(-31),
            NextRetryAfterUtc = DateTime.UtcNow.AddMinutes(-1), // cooldown elapsed
        });
        await db.SaveChangesAsync();

        var called = false;
        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => { called = true; return Task.FromResult<ProviderOutcome>(new ProviderNoMatch()); });

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.True(called);
    }

    [Fact]
    public async Task ProcessSong_CooldownNotElapsed_SkipsProvider()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        song.EnrichmentStatus = EnrichmentStatus.NeedsReview;
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow.AddDays(-1),
            NextRetryAfterUtc = DateTime.UtcNow.AddDays(29), // still cooling down
        });
        await db.SaveChangesAsync();

        var called = false;
        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => { called = true; return Task.FromResult<ProviderOutcome>(new ProviderNoMatch()); });

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.False(called);
    }

    [Fact]
    public async Task ProcessSong_NoMatch_StampsCooldown()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        await orchestrator.ProcessSongAsync(song.Id);

        var attempt = await db.SongProviderAttempts.SingleAsync();
        Assert.Equal(ProviderAttemptStatus.NoMatch, attempt.Status);
        Assert.NotNull(attempt.NextRetryAfterUtc);
        Assert.True(attempt.NextRetryAfterUtc > DateTime.UtcNow.AddDays(29));
    }

    [Fact]
    public async Task ProcessSong_DeletedSong_Skipped()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.DeletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var acoustId = new StubAcoustIdService(_ => throw new InvalidOperationException("should not be called"));
        var orchestrator = CreateOrchestrator(db, acoustId);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Skipped, outcome);
    }

    [Fact]
    public async Task ProcessSong_CapturesOriginalMetadata_BeforeOverwriting()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Original Artist", title: "Original Title");
        song.Album = "Original Album";
        song.Isrc = "USRC12345";
        await db.SaveChangesAsync();

        // Two providers agree at high confidence → strong consensus → a good curated value may be
        // upgraded. The row's Artist/Title are overwritten and the originals captured at that moment.
        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Original Artist Trio", "Original Artist Trio", "Original Title (Remastered)", null, null,
                "mb-789", null, null, "ac-789", null, "AcoustID", 0.97, [], EnrichmentStatus.Matched))));
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Original Artist Trio", "Original Artist Trio", "Original Title (Remastered)", null, null,
                null, null, "spotify-789", null, null, "SpotifyAPI", 0.97, [], EnrichmentStatus.Matched))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify], opts);

        await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.SingleAsync();

        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.True(updated.OriginalMetadataCaptured);
        Assert.Equal("Original Artist", updated.OriginalArtist);
        Assert.Equal("Original Title", updated.OriginalTitle);
        Assert.Equal("Original Album", updated.OriginalAlbum);
        Assert.Equal("USRC12345", updated.OriginalIsrc);
        Assert.NotNull(updated.OriginalMetadataCapturedAtUtc);

        Assert.Equal("Original Artist Trio", updated.Artist);
        Assert.Equal("Original Title (Remastered)", updated.Title);
    }

    [Fact]
    public async Task ProcessSong_OriginalMetadata_NotOverwrittenOnSecondEnrichment()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Already Changed", title: "Already Changed");
        song.OriginalMetadataCaptured = true;
        song.OriginalArtist = "Very Original";
        song.OriginalTitle = "Very Original Title";
        song.OriginalMetadataCapturedAtUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();

        var acoustId = new StubAcoustIdService(_ => Task.FromResult<AcoustIdMatch?>(
            new AcoustIdMatch("mb-999", "acoust-999", "Third Title", "Third Artist", "Third Artist", 0.95f, 240_000)));
        var orchestrator = CreateOrchestrator(db, acoustId);

        await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.SingleAsync();

        Assert.Equal("Very Original", updated.OriginalArtist);
        Assert.Equal("Very Original Title", updated.OriginalTitle);
        Assert.Equal(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), updated.OriginalMetadataCapturedAtUtc);
    }

    [Fact]
    public async Task ProcessSong_ProviderChain_RunsAllProviders_NoEarlyStop()
    {
        // AcoustID no longer short-circuits the chain — every provider runs so candidates can be
        // corroborated. Once they've all had a turn, a clean fingerprint hit that nothing
        // contradicts may stand alone (Matched).
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var called = new List<string>();
        var provider1 = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ =>
            {
                called.Add("AcoustID");
                return Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                    "Matched Artist", "Matched Artist", "Matched Title", null, null,
                    "mb-1", null, null, null, null, "AcoustID", 0.95, [], EnrichmentStatus.Matched)));
            });
        var provider2 = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ =>
            {
                called.Add("SpotifyAPI");
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider1, provider2], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(2, called.Count);
        Assert.Contains("AcoustID", called);
        Assert.Contains("SpotifyAPI", called);

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
    }

    [Fact]
    public async Task ProcessSong_ProviderChain_FallsBackToSecondProvider()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider1 = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));
        var provider2 = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "P2 Artist", "P2 Artist", "P2 Title", null, null,
                null, null, "spotify-1", null, null, "SpotifyAPI", 0.90, [], EnrichmentStatus.Matched))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider1, provider2], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal("SpotifyAPI", updated.MatchedBy);
        Assert.Equal("spotify-1", updated.SpotifyId);
    }

    [Fact]
    public async Task ProcessSong_ProviderChain_SkipsProviderThatCannotHandle()
    {
        await using var db = CreateDb();
        db.Songs.Add(new SongMetadata
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = "/source/no-fp.mp3",
            FileName = "no-fp.mp3",
            Extension = ".mp3",
            FileSizeBytes = 5000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            Title = "Title",
            Fingerprint = null,
            DurationSeconds = null,
            EnrichmentStatus = EnrichmentStatus.Pending,
        });
        await db.SaveChangesAsync();
        var songId = (await db.Songs.SingleAsync()).Id;

        var acoustIdCalled = false;
        var provider1 = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: s => !string.IsNullOrWhiteSpace(s.Fingerprint),
            enrich: _ =>
            {
                acoustIdCalled = true;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });
        var provider2 = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: s => !string.IsNullOrWhiteSpace(s.Artist) && !string.IsNullOrWhiteSpace(s.Title),
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null,
                null, null, null, null, null, "SpotifyAPI", 0.90, [], EnrichmentStatus.Matched))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider1, provider2], opts);
        await orchestrator.ProcessSongAsync(songId);

        Assert.False(acoustIdCalled);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal("SpotifyAPI", updated.MatchedBy);
    }

    [Fact]
    public async Task ProcessSong_ProviderChain_ContinuesAfterProviderException()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider1 = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => throw new HttpRequestException("timeout"));
        var provider2 = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null,
                "mb-1", null, null, null, null, "SpotifyAPI", 0.92, [], EnrichmentStatus.Matched))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider1, provider2], opts);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal("SpotifyAPI", updated.MatchedBy);
    }

    [Fact]
    public async Task ProcessSong_ProviderResult_PersistsSpotifyId()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider = new StubEnrichmentProvider("SpotifyAPI", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", 2024, 5,
                null, null, "spotify-abc", null, "USRC99999", "SpotifyAPI", 0.95,
                [], EnrichmentStatus.Matched))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        var updated = await db.Songs.SingleAsync();
        Assert.Equal("spotify-abc", updated.SpotifyId);
        Assert.Equal("USRC99999", updated.Isrc);
        Assert.Equal(2024, updated.Year);
        Assert.Equal(5, updated.TrackNumber);
        Assert.Equal("SpotifyAPI", updated.MatchedBy);
    }

    [Fact]
    public async Task ProcessSong_DisabledProvider_IsSkipped()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var acoustIdCalled = false;
        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ =>
            {
                acoustIdCalled = true;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });

        var opts = CreateOptions();
        opts.Value.EnableAcoustIdProvider = false;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.False(acoustIdCalled);
    }

    [Fact]
    public async Task ProcessSong_DeezerDisabled_IsSkipped()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var called = false;
        var provider = new StubEnrichmentProvider("Deezer", 250,
            canHandle: _ => true,
            enrich: _ =>
            {
                called = true;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });

        var opts = CreateOptions();
        opts.Value.EnableDeezerProvider = false;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.False(called);
    }

    [Fact]
    public async Task ProcessSong_DeezerEnabled_IsCalled()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var called = false;
        var provider = new StubEnrichmentProvider("Deezer", 250,
            canHandle: _ => true,
            enrich: _ =>
            {
                called = true;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });

        var opts = CreateOptions();
        opts.Value.EnableDeezerProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.True(called);
    }

    [Fact]
    public async Task ProcessSong_AppleMusicDisabled_IsSkipped()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var called = false;
        var provider = new StubEnrichmentProvider("AppleMusic", 350,
            canHandle: _ => true,
            enrich: _ =>
            {
                called = true;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });

        var opts = CreateOptions();
        opts.Value.EnableAppleMusicProvider = false;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.False(called);
    }

    [Fact]
    public async Task ProcessSong_MatchedSong_LyricsFound_SetsFetchedLyricsState()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider = new StubEnrichmentProvider("SpotifyAPI", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null,
                null, null, "spotify-lyrics", null, null, "SpotifyAPI", 0.95, [], EnrichmentStatus.Matched))));
        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("[00:00.00]Hello", "Hello", false)));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts, lrcLibService: lrcLib);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal(1, lrcLib.CallCount);

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal(LyricsStatus.Fetched, updated.LyricsStatus);
        Assert.Equal("[00:00.00]Hello", updated.SyncedLyrics);
        Assert.Equal("Hello", updated.PlainLyrics);
        Assert.False(updated.IsInstrumental);
    }

    [Fact]
    public async Task ProcessSong_MatchedSong_InstrumentalLyrics_SetsInstrumentalState()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider = new StubEnrichmentProvider("SpotifyAPI", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null,
                null, null, "spotify-lyrics", null, null, "SpotifyAPI", 0.95, [], EnrichmentStatus.Matched))));
        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("ignored", "ignored", true)));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts, lrcLibService: lrcLib);
        await orchestrator.ProcessSongAsync(song.Id);

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(LyricsStatus.Instrumental, updated.LyricsStatus);
        Assert.True(updated.IsInstrumental);
        Assert.Null(updated.SyncedLyrics);
        Assert.Null(updated.PlainLyrics);
        Assert.Equal(1, lrcLib.CallCount);
    }

    [Fact]
    public async Task ProcessSong_MatchedSong_LyricsFetchThrows_MarksLyricsFailedButKeepsMatch()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider = new StubEnrichmentProvider("SpotifyAPI", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null,
                null, null, "spotify-lyrics", null, null, "SpotifyAPI", 0.95, [], EnrichmentStatus.Matched))));
        var lrcLib = new StubLrcLibService(_ => throw new HttpRequestException("lrc failed"));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [provider], opts, lrcLibService: lrcLib);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal(LyricsStatus.Failed, updated.LyricsStatus);
        Assert.Equal(1, lrcLib.CallCount);
    }

    // --- Lyrics re-check: LRCLIB gains lyrics over time, so improvable outcomes are asked again ---

    [Fact]
    public async Task RecheckLyrics_UpgradesPlainOnlyToSynced_AndRetagsTheBuiltFile()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Hello", instrumental: false);   // plain only, no LRC at the time
        song.LibraryBuildStatus = LibraryBuildStatus.Done;
        song.DestinationPath = "/dest/Artist/Album/Title.mp3";
        await db.SaveChangesAsync();

        // Someone contributed an LRC since.
        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("[00:00.00]Hello", "Hello", false, 99)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal("[00:00.00]Hello", updated.SyncedLyrics);
        Assert.Equal(LyricsStatus.Fetched, updated.LyricsStatus);
        // The destination file was tagged without the LRC — it has to be rewritten in place.
        Assert.Equal(LibraryBuildStatus.Pending, updated.LibraryBuildStatus);
        Assert.Equal("/dest/Artist/Album/Title.mp3", updated.PreviousDestinationPath);
        // Synced lyrics are terminal: never re-checked again.
        Assert.Null(updated.LyricsNextRecheckAfterUtc);
    }

    [Fact]
    public async Task FetchLyrics_LeavesAloneWordsTheAiButtonStoredWhileLrclibWasAsked()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var options = (DbContextOptions<MusicHoarderDbContext>)db.GetService<IDbContextOptions>();
        var lrcLib = new StubLrcLibService(async _ =>
        {
            // "Sync with AI" found the words on LRCLIB itself and stored them while this lookup ran.
            await using var button = new MusicHoarderDbContext(options);
            var row = await button.Songs.IgnoreQueryFilters().SingleAsync();
            Assert.True(row.TryApplyLyricsUpgrade(null, "Adopted words", instrumental: false, lrclibId: 42));
            await button.SaveChangesAsync();
            return new LyricsResult(null, "Fallback words", false, 99);
        });
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        await orchestrator.FetchLyricsForSongAsync(song.Id);

        await using var fresh = new MusicHoarderDbContext(options);
        var stored = await fresh.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("Adopted words", stored.PlainLyrics);
        Assert.Equal("42", stored.LrclibId);
    }

    [Fact]
    public async Task RecheckLyrics_AppliesItsAnswerToTheSongAsSavedWhileLrclibWasAsked()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, null, instrumental: false);
        await db.SaveChangesAsync();

        var options = (DbContextOptions<MusicHoarderDbContext>)db.GetService<IDbContextOptions>();
        var lrcLib = new StubLrcLibService(async _ =>
        {
            // The AI sync heard no singing and saved its mark while LRCLIB was being asked.
            await using var sweep = new MusicHoarderDbContext(options);
            var row = await sweep.Songs.IgnoreQueryFilters().SingleAsync();
            row.ApplyHeardNoSinging("whisper-test");
            await sweep.SaveChangesAsync();
            return new LyricsResult(null, "Hello", false, 99);
        });
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id));

        await using var fresh = new MusicHoarderDbContext(options);
        var stored = await fresh.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("Hello", stored.PlainLyrics);
        Assert.False(stored.IsInstrumental);
        Assert.Equal(TranscriptionStatus.Completed, stored.TranscriptionStatus);
    }

    [Fact]
    public async Task RecheckLyrics_StillNothingOnLrclib_KeepsLyricsAndBacksOff()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Hello", instrumental: false);
        song.LibraryBuildStatus = LibraryBuildStatus.Done;
        await db.SaveChangesAsync();

        var lrcLib = new StubLrcLibService(_ => Task.FromResult<LyricsResult?>(null));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.False(await orchestrator.RecheckLyricsForSongAsync(song.Id));

        var updated = await db.Songs.SingleAsync();
        // A later empty response must never take away the lyrics we already had.
        Assert.Equal("Hello", updated.PlainLyrics);
        Assert.Equal(LyricsStatus.Fetched, updated.LyricsStatus);
        Assert.Equal(LibraryBuildStatus.Done, updated.LibraryBuildStatus);   // no pointless re-tag
        Assert.Equal(1, updated.LyricsFetchAttempts);
        Assert.NotNull(updated.LyricsNextRecheckAfterUtc);
    }

    [Fact]
    public async Task RecheckLyrics_FetchThrows_LeavesLyricsIntact()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Hello", instrumental: false);
        await db.SaveChangesAsync();

        var lrcLib = new StubLrcLibService(_ => throw new HttpRequestException("lrclib down"));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.False(await orchestrator.RecheckLyricsForSongAsync(song.Id));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal("Hello", updated.PlainLyrics);
        Assert.Equal(LyricsStatus.Fetched, updated.LyricsStatus);   // not downgraded to Failed
        Assert.Equal(1, updated.LyricsFetchAttempts);
    }

    [Fact]
    public async Task RecheckLyrics_HonoursTheBackoffUnlessForced()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.MarkLyricsNotFound();
        song.LyricsNextRecheckAfterUtc = DateTime.UtcNow.AddDays(5);
        await db.SaveChangesAsync();

        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("[00:00.00]Hello", "Hello", false)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.False(await orchestrator.RecheckLyricsForSongAsync(song.Id));
        Assert.Equal(0, lrcLib.CallCount);

        // The user pressing "check again" skips the wait.
        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));
        Assert.Equal(1, lrcLib.CallCount);
        Assert.Equal("[00:00.00]Hello", (await db.Songs.SingleAsync()).SyncedLyrics);
    }

    [Fact]
    public async Task RecheckLyrics_SkipsSongsWithNothingToImprove()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult("[00:00.00]Hello", "Hello", instrumental: false);
        await db.SaveChangesAsync();

        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("[00:00.00]Other", "Other", false)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.False(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        Assert.Equal(0, lrcLib.CallCount);
        Assert.Equal("[00:00.00]Hello", (await db.Songs.SingleAsync()).SyncedLyrics);
    }

    [Fact]
    public async Task FetchLyrics_ForABuiltSong_RetagsInPlaceKeepingTheFileItWasBuiltTo()
    {
        await using var db = CreateDbWithRebuildInterceptor();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.MarkBuildDone("/dest/Some Song.mp3");
        await db.SaveChangesAsync();

        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("[00:00.00]Hello", "Hello", false, 99)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.True(await orchestrator.FetchLyricsForSongAsync(song.Id));

        db.ChangeTracker.Clear();
        var saved = await db.Songs.SingleAsync();
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
        Assert.Equal("/dest/Some Song.mp3", saved.DestinationPath);
        Assert.Equal("/dest/Some Song.mp3", saved.PreviousDestinationPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedStorage_NewLyricsKeepABuiltSongInTheLibrary(bool recheck)
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.AudioAssetId = 7;
        song.MarkBuiltInPlace();
        if (recheck)
            song.ApplyLyricsResult(null, "Hello", instrumental: false);
        await db.SaveChangesAsync();

        var opts = CreateOptions();
        opts.Value.StorageMode = StorageMode.Hosted;
        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("[00:00.00]Hello", "Hello", false, 99)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], opts, lrcLibService: lrcLib);

        Assert.True(recheck
            ? await orchestrator.RecheckLyricsForSongAsync(song.Id)
            : await orchestrator.FetchLyricsForSongAsync(song.Id));

        db.ChangeTracker.Clear();
        var saved = await db.Songs.SingleAsync();
        Assert.Equal("[00:00.00]Hello", saved.SyncedLyrics);
        Assert.True(saved.IsBuilt);
    }

    [Fact]
    public async Task FetchLyrics_ReportsNothingAndLeavesTheBuildAloneWhenTheSongNoLongerNeededIt()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.MarkBuildDone("/dest/Some Song.mp3");
        await db.SaveChangesAsync();

        var options = (DbContextOptions<MusicHoarderDbContext>)db.GetService<IDbContextOptions>();
        var lrcLib = new StubLrcLibService(async _ =>
        {
            await using var button = new MusicHoarderDbContext(options);
            var row = await button.Songs.IgnoreQueryFilters().SingleAsync();
            row.TryApplyLyricsUpgrade(null, "Adopted words", instrumental: false, lrclibId: 42);
            await button.SaveChangesAsync();
            return new LyricsResult(null, "Fallback words", false, 99);
        });
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib);

        Assert.False(await orchestrator.FetchLyricsForSongAsync(song.Id));

        await using var fresh = new MusicHoarderDbContext(options);
        Assert.Equal(LibraryBuildStatus.Done, (await fresh.Songs.IgnoreQueryFilters().SingleAsync()).LibraryBuildStatus);
    }

    [Fact]
    public async Task FetchLyrics_LrclibEmpty_UsesGeniusAndLabelsTheOrigin()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: new StubLrcLibService(_ => Task.FromResult<LyricsResult?>(null)), geniusService: genius);

        Assert.True(await orchestrator.FetchLyricsForSongAsync(song.Id));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(LyricsStatus.Fetched, updated.LyricsStatus);
        Assert.Equal("Scheisse\nEyo, Gubes", updated.PlainLyrics);
        Assert.Null(updated.SyncedLyrics);
        Assert.Equal(LyricsOrigin.Genius, updated.LyricsOrigin);
        Assert.Equal(4242, updated.GeniusSongId);
    }

    [Fact]
    public async Task FetchLyrics_LrclibHasLyrics_NeverAsksGenius()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult(null, "Hello", false, LrclibId: 7)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib, geniusService: genius);

        await orchestrator.FetchLyricsForSongAsync(song.Id);

        Assert.Equal(0, genius.CallCount);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal("Hello", updated.PlainLyrics);
        Assert.Equal(LyricsOrigin.Lrclib, updated.LyricsOrigin);
    }

    [Fact]
    public async Task FetchLyrics_LrclibSaysInstrumental_NeverAsksGenius()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult(null, null, true, LrclibId: 7)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib, geniusService: genius);

        await orchestrator.FetchLyricsForSongAsync(song.Id);

        Assert.Equal(0, genius.CallCount);
        Assert.Equal(LyricsStatus.Instrumental, (await db.Songs.SingleAsync()).LyricsStatus);
    }

    [Fact]
    public async Task FetchLyrics_GeniusDisabled_NeverAsksGenius()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var opts = CreateOptions();
        opts.Value.EnableGeniusLyrics = false;
        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], opts, new StubLrcLibService(_ => Task.FromResult<LyricsResult?>(null)), genius);

        await orchestrator.FetchLyricsForSongAsync(song.Id);

        Assert.Equal(0, genius.CallCount);
        Assert.Equal(LyricsStatus.NotFound, (await db.Songs.SingleAsync()).LyricsStatus);
    }

    [Fact]
    public async Task FetchLyrics_GeniusUnavailable_LeavesTheSongAsLrclibLeftIt()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(null));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: new StubLrcLibService(_ => Task.FromResult<LyricsResult?>(null)), geniusService: genius);

        await orchestrator.FetchLyricsForSongAsync(song.Id);

        Assert.Equal(1, genius.CallCount);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal(LyricsStatus.NotFound, updated.LyricsStatus);
        Assert.Equal(LyricsOrigin.Lrclib, updated.LyricsOrigin);
        Assert.Null(updated.GeniusSongId);
    }

    [Fact]
    public async Task RecheckLyrics_NotFoundSong_GetsGeniusWhenLrclibStillHasNothing()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.MarkLyricsNotFound();
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: new StubLrcLibService(_ => Task.FromResult<LyricsResult?>(null)), geniusService: genius);

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(LyricsStatus.Fetched, updated.LyricsStatus);
        Assert.Equal(LyricsOrigin.Genius, updated.LyricsOrigin);
        Assert.Equal(4242, updated.GeniusSongId);
    }

    [Fact]
    public async Task RecheckLyrics_SongWithGeniusLyrics_IsUpgradedToLrclibSyncedAndRelabelled()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Scheisse", false, origin: LyricsOrigin.Genius, geniusSongId: 4242);
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var lrcLib = new StubLrcLibService(_ =>
            Task.FromResult<LyricsResult?>(new LyricsResult("[00:01.00]Scheisse", "Scheisse", false, LrclibId: 9)));
        var orchestrator = CreateOrchestratorWithProviders(db, [], lrcLibService: lrcLib, geniusService: genius);

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        Assert.Equal(0, genius.CallCount);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal("[00:01.00]Scheisse", updated.SyncedLyrics);
        Assert.Equal(LyricsOrigin.Lrclib, updated.LyricsOrigin);
        Assert.Null(updated.GeniusSongId);
        Assert.Equal("9", updated.LrclibId);
    }

    [Fact]
    public async Task RecheckLyrics_SongWithLyrics_IsNeverReplacedByGenius()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Hello", false, lrclibId: 7);
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: new StubLrcLibService(_ => Task.FromResult<LyricsResult?>(null)), geniusService: genius);

        Assert.False(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        Assert.Equal(0, genius.CallCount);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal("Hello", updated.PlainLyrics);
        Assert.Equal(LyricsOrigin.Lrclib, updated.LyricsOrigin);
    }

    [Fact]
    public async Task ProcessSong_MatchPreservesExistingArtist_WhenMatchArtistIsBlank()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Existing Artist", title: "Existing Title");
        await db.SaveChangesAsync();

        // Winners have blank Artist → merge must preserve the existing Artist while still
        // upgrading the Title under strong consensus.
        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "", "", "Existing Title (Remastered)", null, null,
                "mb-blank", null, null, null, null, "AcoustID", 0.97, [], EnrichmentStatus.Matched))));
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "", "", "Existing Title (Remastered)", null, null,
                null, null, "spotify-blank", null, null, "SpotifyAPI", 0.97, [], EnrichmentStatus.Matched))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify], opts);

        await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.SingleAsync();

        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.Equal("Existing Artist", updated.Artist);
        Assert.Equal("Existing Title (Remastered)", updated.Title);
    }

    [Fact]
    public async Task ProcessSong_StampsEnrichmentLastAttemptedAtUtc()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        await db.SaveChangesAsync();

        var before = DateTime.UtcNow;
        var acoustId = new StubAcoustIdService(_ => Task.FromResult<AcoustIdMatch?>(
            new AcoustIdMatch("mb-ts", "acoust-ts", "Title", "Artist", "Artist", 0.95f, 240_000)));
        var orchestrator = CreateOrchestrator(db, acoustId);

        await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.SingleAsync();

        Assert.NotNull(updated.EnrichmentLastAttemptedAtUtc);
        Assert.True(updated.EnrichmentLastAttemptedAtUtc >= before);
    }

    [Fact]
    public async Task ProcessSong_RateLimited_RecordsRateLimitedAttempt_StatusStaysPending()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(
                new ProviderRateLimited(TimeSpan.FromSeconds(30))));

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.Equal(EnrichmentOutcome.Skipped, outcome);
        Assert.Equal(EnrichmentStatus.Pending, updated.EnrichmentStatus);
        Assert.Contains(updated.ProviderAttempts, a =>
            a.Provider == EnrichmentProvider.AcoustID
            && a.Status == ProviderAttemptStatus.RateLimited
            && a.RetryAfterUtc.HasValue);
    }

    [Fact]
    public async Task ProcessSong_ExistingTerminalAttempt_SkipsProvider()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow.AddMinutes(-5),
        });
        await db.SaveChangesAsync();

        var wasCalled = false;
        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ =>
            {
                wasCalled = true;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        await orchestrator.ProcessSongAsync(song.Id);

        Assert.False(wasCalled);
    }

    [Fact]
    public async Task ProcessSong_RateLimitedAttemptPastRetry_RetriesProvider()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.RateLimited,
            AttemptedAtUtc = DateTime.UtcNow.AddMinutes(-10),
            RetryAfterUtc = DateTime.UtcNow.AddMinutes(-1),
        });
        await db.SaveChangesAsync();

        var wasCalled = false;
        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ =>
            {
                wasCalled = true;
                return Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                    "Artist", "Artist", "Title", null, null,
                    "mb-1", null, null, null, null, "AcoustID", 0.95, [], EnrichmentStatus.Matched)));
            });

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        // The rate-limited AcoustID attempt is retried (the point of this test). The retried hit is
        // clean and unambiguous, and AcoustID is the only enabled provider, so it stands alone.
        Assert.True(wasCalled);
        Assert.Equal(EnrichmentOutcome.Matched, outcome);
    }

    [Fact]
    public async Task ProcessSong_ProviderNoMatch_WithBestCandidate_PersistsCandidateJson()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var bestCandidate = new EnrichmentProviderResult(
            Artist: "Spotify Artist",
            AlbumArtist: "Spotify Artist",
            Title: "Spotify Title",
            Year: 2018,
            TrackNumber: 4,
            MusicBrainzId: null,
            MusicBrainzReleaseId: null,
            SpotifyId: "spotify-near-miss",
            AcoustIdTrackId: null,
            Isrc: null,
            MatchedBy: "SpotifyAPI",
            MatchConfidence: 0.42,
            MatchWarnings: ["artist_mismatch"],
            RecommendedStatus: EnrichmentStatus.NeedsReview,
            Album: "Spotify Album");

        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch(bestCandidate)));

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        await orchestrator.ProcessSongAsync(song.Id);

        var attempt = await db.SongProviderAttempts.SingleAsync();
        Assert.Equal(ProviderAttemptStatus.NoMatch, attempt.Status);
        Assert.NotNull(attempt.MatchedDataJson);

        var roundTrip = JsonSerializer.Deserialize<EnrichmentProviderResult>(attempt.MatchedDataJson!);
        Assert.NotNull(roundTrip);
        Assert.Equal("Spotify Title", roundTrip!.Title);
        Assert.Equal("Spotify Artist", roundTrip.Artist);
        Assert.Equal("spotify-near-miss", roundTrip.SpotifyId);
        Assert.Equal(0.42, roundTrip.MatchConfidence);
        Assert.Contains("artist_mismatch", roundTrip.MatchWarnings);
    }

    [Fact]
    public async Task ProcessSong_NeedsReviewProviderHit_DoesNotPoisonNextProviderQuery()
    {
        // Regression: this reproduces the "4 Raws / EsDeeKid → Arctic Monkeys / Balaclava" failure.
        // AcoustID matched a wrong recording but correctly recommended NeedsReview. Previously,
        // the orchestrator applied the wrong metadata to the row anyway, so when Spotify ran next
        // it saw "Arctic Monkeys / Balaclava" instead of the original "EsDeeKid / 4 Raws", then
        // happily found that exact track on Spotify and persisted IDs/album for the wrong song.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "EsDeeKid", title: "4 Raws");
        song.Album = "Rebel";
        await db.SaveChangesAsync();

        string? observedSpotifyArtist = null;
        string? observedSpotifyTitle = null;

        var acoustIdProvider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                Artist: "Arctic Monkeys",
                AlbumArtist: "Arctic Monkeys",
                Title: "Balaclava",
                Year: null,
                TrackNumber: null,
                MusicBrainzId: "mb-wrong",
                MusicBrainzReleaseId: null,
                SpotifyId: null,
                AcoustIdTrackId: "acoust-wrong",
                Isrc: null,
                MatchedBy: "AcoustID",
                MatchConfidence: 0.279,
                MatchWarnings: ["artist_mismatch", "duration_mismatch", "title_mismatch"],
                RecommendedStatus: EnrichmentStatus.NeedsReview))));

        var spotifyProvider = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: s =>
            {
                observedSpotifyArtist = s.Artist;
                observedSpotifyTitle = s.Title;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            });

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustIdProvider, spotifyProvider], opts);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);

        // Spotify must have seen the original artist/title — never the AcoustID-suggested wrong values.
        Assert.Equal("EsDeeKid", observedSpotifyArtist);
        Assert.Equal("4 Raws", observedSpotifyTitle);

        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();
        Assert.Equal("EsDeeKid", updated.Artist);
        Assert.Equal("4 Raws", updated.Title);
        Assert.Equal("Rebel", updated.Album);
        Assert.Null(updated.MusicBrainzId);
        Assert.Null(updated.AcoustIdTrackId);

        // Bookkeeping: row tracks the best candidate's confidence so reviewers/bulk-approve can find it.
        Assert.Equal("AcoustID", updated.MatchedBy);
        Assert.Equal(0.279, updated.MatchConfidence);

        // Both attempts persisted; AcoustID's wrong candidate is preserved for the review UI.
        Assert.Equal(2, updated.ProviderAttempts.Count);
        var acoustIdAttempt = updated.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.AcoustID);
        Assert.Equal(ProviderAttemptStatus.Matched, acoustIdAttempt.Status);
        Assert.NotNull(acoustIdAttempt.MatchedDataJson);
        var candidate = JsonSerializer.Deserialize<EnrichmentProviderResult>(acoustIdAttempt.MatchedDataJson!);
        Assert.Equal("Arctic Monkeys", candidate!.Artist);
        Assert.Equal("Balaclava", candidate.Title);
    }

    [Fact]
    public async Task ProcessSong_NeedsReviewProviderHit_TracksHighestConfidenceCandidate()
    {
        // Two providers both return NeedsReview at different confidences. The row's MatchedBy /
        // MatchConfidence should reflect the higher-confidence candidate so it can be picked up
        // by /songs/bulk-approve at minConfidence ≥ that value.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var lowConf = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null, "mb-low", null, null, null, null,
                "AcoustID", 0.40, [], EnrichmentStatus.NeedsReview))));
        var highConf = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", 2024, null, null, null, "spot-high", null, null,
                "SpotifyAPI", 0.78, [], EnrichmentStatus.NeedsReview))));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [lowConf, highConf], opts);
        await orchestrator.ProcessSongAsync(song.Id);

        var updated = await db.Songs.SingleAsync();
        Assert.Equal("SpotifyAPI", updated.MatchedBy);
        Assert.Equal(0.78, updated.MatchConfidence);
    }

    [Fact]
    public async Task ProcessSong_ProviderNoMatch_WithoutBestCandidate_PersistsNullJson()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var provider = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));

        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);
        await orchestrator.ProcessSongAsync(song.Id);

        var attempt = await db.SongProviderAttempts.SingleAsync();
        Assert.Equal(ProviderAttemptStatus.NoMatch, attempt.Status);
        Assert.Null(attempt.MatchedDataJson);
    }

    [Fact]
    public async Task ComputeSummaryStatus_AllProvidersNoMatch_ReturnsNeedsReview()
    {
        var enabledProviders = new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID };
        var song = CreateSongWithAttempts(
            (EnrichmentProvider.AcoustID, ProviderAttemptStatus.NoMatch));

        var status = song.ComputeSummaryStatus(enabledProviders);

        Assert.Equal(EnrichmentStatus.NeedsReview, status);
    }

    [Fact]
    public async Task ComputeSummaryStatus_SomeRateLimited_ReturnsPending()
    {
        var enabledProviders = new HashSet<EnrichmentProvider>
            { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI };
        var song = CreateSongWithAttempts(
            (EnrichmentProvider.AcoustID, ProviderAttemptStatus.NoMatch),
            (EnrichmentProvider.SpotifyAPI, ProviderAttemptStatus.RateLimited));

        var status = song.ComputeSummaryStatus(enabledProviders);

        Assert.Equal(EnrichmentStatus.Pending, status);
    }

    [Fact]
    public async Task ComputeSummaryStatus_SingleCleanAcoustIdCandidate_Matched()
    {
        // A lone *clean, unambiguous* AcoustID candidate (validator recommended Matched, no
        // multiple_candidates) is acoustically authoritative and may stand alone.
        var enabledProviders = new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID };
        var song = CreateSongWithCandidate(
            EnrichmentProvider.AcoustID,
            new EnrichmentProviderResult("Artist", "Artist", "Title", null, null,
                "mb-1", null, null, "ac-1", null, "AcoustID", 0.95, [], EnrichmentStatus.Matched));

        var status = song.ComputeSummaryStatus(enabledProviders);

        Assert.Equal(EnrichmentStatus.Matched, status);
    }

    [Fact]
    public async Task ComputeSummaryStatus_AmbiguousAcoustIdCandidate_NeedsReview()
    {
        // multiple_candidates → the fingerprint matched several recordings → cannot stand alone.
        var enabledProviders = new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID };
        var song = CreateSongWithCandidate(
            EnrichmentProvider.AcoustID,
            new EnrichmentProviderResult("Artist", "Artist", "Title", null, null,
                "mb-1", null, null, "ac-1", null, "AcoustID", 0.95, ["multiple_candidates"], EnrichmentStatus.Matched));

        var status = song.ComputeSummaryStatus(enabledProviders);

        Assert.Equal(EnrichmentStatus.NeedsReview, status);
    }

    [Fact]
    public async Task ComputeSummaryStatus_TwoProvidersAgree_ReturnsMatched()
    {
        var enabledProviders = new HashSet<EnrichmentProvider>
            { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI };
        var song = CreateSongWithCandidate(
            EnrichmentProvider.AcoustID,
            new EnrichmentProviderResult("Daft Punk", "Daft Punk", "One More Time", null, null,
                "mb-1", null, null, "ac-1", null, "AcoustID", 0.80, [], EnrichmentStatus.Matched));
        AddCandidate(song, EnrichmentProvider.SpotifyAPI,
            new EnrichmentProviderResult("Daft Punk", "Daft Punk", "One More Time", 2001, null,
                null, null, "spot-1", null, null, "SpotifyAPI", 0.75, [], EnrichmentStatus.NeedsReview));

        var status = song.ComputeSummaryStatus(enabledProviders);

        Assert.Equal(EnrichmentStatus.Matched, status);
    }

    [Fact]
    public async Task ProcessSong_AcoustIdMbid_NotGossipedToMusicBrainz_SearchesIndependently()
    {
        // Identifier gossip is gone: a recording MBID AcoustID discovered is NOT written onto the
        // row mid-pass, so MusicBrainzWeb never receives it and must match independently. This is
        // what prevents a wrong fingerprint MBID from being "confirmed" by an exact lookup it
        // seeded itself. The MB stub here only matches when handed an MBID (modelling an exact
        // lookup), so without the gossip it returns no match and the lone fingerprint stays in
        // review instead of auto-matching on manufactured corroboration.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Juice WRLD", title: "Lucid Dreams");
        await db.SaveChangesAsync();

        string? musicBrainzSawMbid = "<<unset>>";
        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Juice WRLD", "Juice WRLD", "Lucid Dreams", null, null,
                "mb-777", null, null, "acoust-1", null, "AcoustID", 0.70, [], EnrichmentStatus.NeedsReview))));
        var musicBrainz = new StubEnrichmentProvider("MusicBrainzWeb", 200,
            canHandle: s => !string.IsNullOrWhiteSpace(s.MusicBrainzId)
                || (!string.IsNullOrWhiteSpace(s.Artist) && !string.IsNullOrWhiteSpace(s.Title)),
            enrich: s =>
            {
                musicBrainzSawMbid = s.MusicBrainzId;
                // Models an exact-MBID lookup: only "finds" the recording when handed an MBID.
                return Task.FromResult<ProviderOutcome>(string.IsNullOrWhiteSpace(s.MusicBrainzId)
                    ? new ProviderNoMatch()
                    : new ProviderMatched(new EnrichmentProviderResult(
                        "Juice WRLD", "Juice WRLD", "Lucid Dreams", 2018, null,
                        "mb-777", null, null, null, null, "MusicBrainzWeb", 0.90, [], EnrichmentStatus.Matched)));
            });

        var opts = CreateOptions();
        opts.Value.EnableMusicBrainzWebProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, musicBrainz], opts);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Null(musicBrainzSawMbid);
        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.NeedsReview, updated.EnrichmentStatus);
        Assert.Null(updated.MusicBrainzId);
    }

    [Fact]
    public async Task ProcessSong_CandidateIdentifier_NotPersisted_WhenNotConsensusWinner()
    {
        // A NeedsReview verdict (no consensus winner) must never write a candidate's MBID onto the
        // row — the user-visible identifiers stay untouched until a real match is applied.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Artist", title: "Title");
        await db.SaveChangesAsync();

        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Artist", "Artist", "Title", null, null,
                "mb-candidate", null, null, "ac-1", null, "AcoustID", 0.70, [], EnrichmentStatus.NeedsReview))));
        var musicBrainz = new StubEnrichmentProvider("MusicBrainzWeb", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));

        var opts = CreateOptions();
        opts.Value.EnableMusicBrainzWebProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, musicBrainz], opts);
        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
        var updated = await db.Songs.SingleAsync();
        Assert.Null(updated.MusicBrainzId);
    }

    [Fact]
    public async Task ProcessSong_NoEnabledProviderCanFullyHandle_SurfacesNeedsReview_NotSilentPending()
    {
        // A fingerprint-less leak that AcoustID can't handle and a name-based provider can't match
        // must surface for review (visible in the "missing" section) rather than dead-ending
        // silently in Pending. We never force a terminal Failed.
        await using var db = CreateDb();
        db.Songs.Add(new SongMetadata
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = "/root/music/Some Artist/Leak/unreleased.mp3",
            FileName = "unreleased.mp3",
            Extension = ".mp3",
            FileSizeBytes = 5000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Some Artist",
            Title = "Unreleased Leak",
            Fingerprint = null,
            DurationSeconds = null,
            EnrichmentStatus = EnrichmentStatus.Pending,
        });
        await db.SaveChangesAsync();
        var songId = (await db.Songs.SingleAsync()).Id;

        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: s => !string.IsNullOrWhiteSpace(s.Fingerprint),
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify], opts);
        var outcome = await orchestrator.ProcessSongAsync(songId);

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
        var updated = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.NeedsReview, updated.EnrichmentStatus);
    }

    // A community tracker handles only its allowlisted artists and records no attempt on any other
    // song, so it must not stop the rest of the providers' answers from being the whole picture.
    [Fact]
    public async Task ProcessSong_TrackerCannotHandleSong_CleanFingerprintMatchesAlone()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        var opts = TrackerEnabled();
        var acoustId = RealAcoustId(
            new AcoustIdMatch("mb-123", "acoust-123", "Some Song", "Some Artist", "Some Artist", 0.95f, 240_000));
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, TrackerForOtherArtists()], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal("AcoustID", song.MatchedBy);
        Assert.Equal("mb-123", song.MusicBrainzId);
    }

    [Fact]
    public async Task ProcessSong_TrackerCannotHandleSong_ReviewKeepsTheBestCandidate()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        var acoustId = new StubEnrichmentProvider("AcoustID", 100, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Some Artist", "Some Artist", "Some Song", null, null,
                "mb-123", null, null, "acoust-123", null, "AcoustID", 0.95,
                ["multiple_candidates"], EnrichmentStatus.Matched))));
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, TrackerForOtherArtists()], TrackerEnabled());

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
        Assert.Equal("AcoustID", song.MatchedBy);
        Assert.Equal(0.95, song.MatchConfidence);
    }

    [Fact]
    public async Task ProcessSong_TrackerCannotHandleSong_ProviderErrorIsFailed()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        var acoustId = new StubEnrichmentProvider("AcoustID", 100, canHandle: _ => true,
            enrich: _ => throw new HttpRequestException("connection refused"));
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, TrackerForOtherArtists()], TrackerEnabled());

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Failed, outcome);
        Assert.Equal(EnrichmentStatus.Failed, song.EnrichmentStatus);
    }

    // AcoustID's names are checked against an untagged file's path, the same way the name-based
    // providers' are: a path that names something else leaves the fingerprint needing a second voice.
    [Fact]
    public async Task ProcessSong_UntaggedFile_FingerprintOfAnotherSong_NeedsReview()
    {
        await using var db = CreateDb();
        var song = AddUntaggedSong(db, "/source/Some Band/Demo Album/My Demo.mp3");
        await db.SaveChangesAsync();

        var opts = TrackerEnabled();
        opts.Value.EnableSpotifyApiProvider = true;
        var acoustId = RealAcoustId(
            new AcoustIdMatch("mb-other", "acoust-other", "Other Song", "Other Artist", "Other Artist", 0.95f, 240_000));
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify, TrackerForOtherArtists()], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
        Assert.Null(song.Title);
        Assert.Null(song.MusicBrainzId);
    }

    [Fact]
    public async Task ProcessSong_UntaggedFile_StoredFingerprintOfAnotherSong_NeedsReview()
    {
        // A match AcoustID stored before this check existed is kept and never re-run, so the
        // check has to hold for it too.
        await using var db = CreateDb();
        var song = AddUntaggedSong(db, "/source/Some Band/Demo Album/My Demo.mp3");
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = JsonSerializer.Serialize(new EnrichmentProviderResult(
                "Other Artist", "Other Artist", "Other Song", null, null, "mb-other", null, null, "acoust-other", null,
                "AcoustID", 0.95, [], EnrichmentStatus.Matched)),
        });
        await db.SaveChangesAsync();

        var opts = TrackerEnabled();
        opts.Value.EnableSpotifyApiProvider = true;
        var acoustId = new StubEnrichmentProvider("AcoustID", 100, canHandle: _ => true,
            enrich: _ => throw new InvalidOperationException("a stored match is not re-run"));
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify, TrackerForOtherArtists()], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
        Assert.Null(song.MusicBrainzId);
    }

    [Fact]
    public async Task ProcessSong_UntaggedFile_FingerprintOfTheSongItsPathNames_MatchesAlone()
    {
        await using var db = CreateDb();
        var song = AddUntaggedSong(db, "/source/Some Band/Demo Album/01 My Demo.mp3");
        await db.SaveChangesAsync();

        var opts = TrackerEnabled();
        opts.Value.EnableSpotifyApiProvider = true;
        var acoustId = RealAcoustId(
            new AcoustIdMatch("mb-demo", "acoust-demo", "My Demo (Remastered)", "Some Band", "Some Band", 0.95f, 240_000));
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify, TrackerForOtherArtists()], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal("mb-demo", song.MusicBrainzId);
    }

    private static SongMetadata AddUntaggedSong(MusicHoarderDbContext db, string sourcePath)
    {
        var song = AddPendingSong(db);
        song.SourcePath = sourcePath;
        song.FileName = Path.GetFileName(sourcePath);
        song.Artist = null;
        song.Title = null;
        return song;
    }

    private static AcoustIdEnrichmentProvider RealAcoustId(AcoustIdMatch match) =>
        new(new StubAcoustIdService(_ => Task.FromResult<AcoustIdMatch?>(match)),
            new AcoustIdMatchValidator(), NullLogger<AcoustIdEnrichmentProvider>.Instance);

    private static StubEnrichmentProvider TrackerForOtherArtists() =>
        new("Tracker", 50, canHandle: _ => false,
            enrich: _ => throw new InvalidOperationException("the tracker cannot handle this song"));

    private static IOptions<MusicEnricherOptions> TrackerEnabled()
    {
        var opts = CreateOptions();
        opts.Value.EnableTrackerProvider = true;
        return opts;
    }

    // Spotify reporting 2019 leaves the year a tie the row's current year breaks, so the healer's
    // correction changes the verdict itself.
    [Theory]
    [InlineData(2018)]
    [InlineData(2019)]
    public async Task ProcessSong_BuiltMatchedSong_RateLimitedAgain_LeavesTheSongAndItsBuildAlone(int spotifyYear)
    {
        // The retry sweep re-queues a Matched, built song whenever its rate-limited provider is due.
        // When that provider is rate-limited again, nothing new is known, so the re-run must not apply
        // the old winner over the album split healer's correction: that reset the build, the next
        // build's heal corrected the year back, and the two went round every sweep.
        await using var db = CreateDbWithRebuildInterceptor();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        var acoustId = AgreeingProvider("AcoustID", 100, year: 2018);
        var spotify = AgreeingProvider("SpotifyAPI", 200, year: spotifyYear);
        var musicBrainzCalls = 0;
        var musicBrainz = new StubEnrichmentProvider("MusicBrainzWeb", 300, canHandle: _ => true,
            enrich: _ =>
            {
                musicBrainzCalls++;
                return Task.FromResult<ProviderOutcome>(new ProviderRateLimited(TimeSpan.FromSeconds(1)));
            });
        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        opts.Value.EnableMusicBrainzWebProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify, musicBrainz], opts);

        Assert.Equal(EnrichmentOutcome.Matched, await orchestrator.ProcessSongAsync(song.Id));
        Assert.Equal(2018, song.Year);

        song.HealAlbumIdentity(new MusicHoarder.Api.Library.AlbumIdentity(
            "Some Album", "Some Artist", 2019, false, null, null, null, null, null, null), DateTime.UtcNow);
        song.RequeueForRetag();
        await db.SaveChangesAsync();
        song.MarkBuildDone("/dest/Some Artist/Some Album/Some Song.mp3");
        await db.SaveChangesAsync();
        var builtAt = song.LibraryBuiltAtUtc;
        var changesBefore = await db.SongMetadataChanges.CountAsync();

        for (var lap = 0; lap < 2; lap++)
        {
            song.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.MusicBrainzWeb)
                .RetryAfterUtc = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();

            Assert.Equal(EnrichmentOutcome.Matched, await orchestrator.ProcessSongAsync(song.Id));
        }

        Assert.Equal(3, musicBrainzCalls);
        Assert.Equal(changesBefore, await db.SongMetadataChanges.CountAsync());
        Assert.Equal(2019, song.Year);
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.Equal(builtAt, song.LibraryBuiltAtUtc);
        Assert.True(song.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.MusicBrainzWeb)
            .RetryAfterUtc > DateTime.UtcNow, "the rate-limited attempt's next retry was saved");
    }

    [Fact]
    public async Task ProcessSong_BuiltMatchedSong_NewCandidateOnRetry_IsStillApplied()
    {
        await using var db = CreateDbWithRebuildInterceptor();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        var musicBrainzAnswers = false;
        var musicBrainz = new StubEnrichmentProvider("MusicBrainzWeb", 300, canHandle: _ => true,
            enrich: _ => Task.FromResult(musicBrainzAnswers
                ? (ProviderOutcome)new ProviderMatched(new EnrichmentProviderResult(
                    "Some Artist", "Some Artist", "Some Song", 2018, null, "mb-1", "release-1", null, null, null,
                    "MusicBrainzWeb", 0.95, [], EnrichmentStatus.Matched))
                : new ProviderRateLimited(TimeSpan.FromSeconds(1))));
        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        opts.Value.EnableMusicBrainzWebProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db,
            [AgreeingProvider("AcoustID", 100, year: 2018), AgreeingProvider("SpotifyAPI", 200, year: 2018), musicBrainz],
            opts);

        await orchestrator.ProcessSongAsync(song.Id);
        song.MarkBuildDone("/dest/Some Artist/Some Song.mp3");
        song.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.MusicBrainzWeb)
            .RetryAfterUtc = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();

        musicBrainzAnswers = true;
        Assert.Equal(EnrichmentOutcome.Matched, await orchestrator.ProcessSongAsync(song.Id));

        Assert.Equal("release-1", song.MusicBrainzReleaseId);
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
    }

    [Fact]
    public async Task ProcessSong_BuiltMatchedSong_WinnerDisabled_AppliesTheRemainingWinner()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        var tracker = AgreeingProvider("Tracker", 100, year: 2018);
        var spotify = AgreeingProvider("SpotifyAPI", 200, year: 2018);
        var retryCalls = 0;
        var musicBrainz = new StubEnrichmentProvider("MusicBrainzWeb", 300, _ => true, _ =>
        {
            retryCalls++;
            return Task.FromResult<ProviderOutcome>(new ProviderRateLimited(TimeSpan.FromHours(1)));
        });
        IEnrichmentProvider[] providers = [tracker, spotify, musicBrainz];
        var opts = CreateOptions();
        opts.Value.EnableTrackerProvider = true;
        opts.Value.EnableSpotifyApiProvider = true;
        opts.Value.EnableMusicBrainzWebProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, providers, opts);
        Assert.Equal(EnrichmentOutcome.Matched, await orchestrator.ProcessSongAsync(song.Id));
        Assert.Equal("Tracker", song.MatchedBy);

        song.MarkBuildDone("/dest/Some Song.mp3");
        var retry = song.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.MusicBrainzWeb);
        retry.RetryAfterUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.Contains(song.Id, await EnrichmentQueries.RetryableSongIdsAsync(
            db, orchestrator, DateTime.UtcNow, ignoreQueryFilters: true, CancellationToken.None));

        opts.Value.EnableTrackerProvider = false;
        orchestrator = CreateOrchestratorWithProviders(db, providers, opts);
        Assert.Equal(EnrichmentOutcome.Matched, await orchestrator.ProcessSongAsync(song.Id));

        db.ChangeTracker.Clear();
        var saved = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync(s => s.Id == song.Id);
        Assert.Equal(2, retryCalls);
        Assert.True(saved.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.MusicBrainzWeb)
            .RetryAfterUtc > DateTime.UtcNow);
        Assert.Equal("SpotifyAPI", saved.MatchedBy);
    }

    [Fact]
    public async Task ProcessSong_FailedSong_RetryFailsDifferently_RecordsTheNewError()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        var error = "initial error";
        var provider = new StubEnrichmentProvider("AcoustID", 100, _ => true,
            _ => Task.FromException<ProviderOutcome>(new InvalidOperationException(error)));
        var orchestrator = CreateOrchestratorWithProviders(db, [provider]);

        Assert.Equal(EnrichmentOutcome.Failed, await orchestrator.ProcessSongAsync(song.Id));
        Assert.Equal(error, song.EnrichmentError);

        error = "different retry error";
        song.ProviderAttempts.Single().NextRetryAfterUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.Equal(EnrichmentOutcome.Failed, await orchestrator.ProcessSongAsync(song.Id));

        db.ChangeTracker.Clear();
        var saved = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync(s => s.Id == song.Id);
        Assert.Equal(error, saved.ProviderAttempts.Single().Error);
        Assert.True(saved.ProviderAttempts.Single().NextRetryAfterUtc > DateTime.UtcNow);
        Assert.Equal(error, saved.EnrichmentError);
    }

    [Theory]
    [InlineData(EnrichmentStatus.Matched)]
    [InlineData(EnrichmentStatus.NeedsReview)]
    public async Task ProcessSong_SameWinner_NewCorroboration_AppliesTheChangedVerdict(
        EnrichmentStatus status)
    {
        await using var db = CreateDbWithRebuildInterceptor();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();

        List<string> warnings = status == EnrichmentStatus.NeedsReview ? ["title_mismatch"] : [];
        AddCandidate(song, EnrichmentProvider.SpotifyAPI, new EnrichmentProviderResult(
            "Some Artist", "Some Artist", "Some Song", null, null, "mb-1", null, null, null, null,
            "SpotifyAPI", 0.9, warnings, status));
        AddCandidate(song, EnrichmentProvider.AcoustID, new EnrichmentProviderResult(
            "Some Artist", "Some Artist", "Some Song", 2018, 3, "mb-1", null, null, null, null,
            "AcoustID", 0.9, [], EnrichmentStatus.Matched, Album: "Some Album"));
        await db.SaveChangesAsync();

        var retryCalls = 0;
        IEnrichmentProvider[] providers =
        [
            AgreeingProvider("SpotifyAPI", 100, year: 2020),
            AgreeingProvider("AcoustID", 200, year: 2018),
            new StubEnrichmentProvider("MusicBrainzWeb", 300, _ => true, _ =>
            {
                retryCalls++;
                return Task.FromResult<ProviderOutcome>(new ProviderNoMatch());
            }),
        ];
        var options = CreateOptions();
        options.Value.EnableAcoustIdProvider = false;
        options.Value.EnableSpotifyApiProvider = true;
        options.Value.EnableMusicBrainzWebProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, providers, options);
        var outcome = status == EnrichmentStatus.Matched ? EnrichmentOutcome.Matched : EnrichmentOutcome.NeedsReview;
        Assert.Equal(outcome, await orchestrator.ProcessSongAsync(song.Id));
        Assert.Equal("SpotifyAPI", song.MatchedBy);
        Assert.Equal(0.9, song.MatchConfidence);
        Assert.Null(song.Album);

        song.MarkBuildDone("/dest/Some Song.mp3");
        song.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.MusicBrainzWeb)
            .NextRetryAfterUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        options.Value.EnableAcoustIdProvider = true;
        var verdict = ConsensusEvaluator.Evaluate(
            song, new HashSet<EnrichmentProvider>
            {
                EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI, EnrichmentProvider.MusicBrainzWeb,
            },
            ConsensusEvaluator.DefaultIdentityOptions);
        Assert.Equal(status, verdict.Status);
        Assert.Equal("SpotifyAPI", verdict.Winner?.MatchedBy);
        Assert.Equal(0.99, verdict.Confidence);
        if (status == EnrichmentStatus.Matched)
            Assert.Equal("Some Album", verdict.Winner?.Album);

        orchestrator = CreateOrchestratorWithProviders(db, providers, options);
        Assert.Equal(outcome, await orchestrator.ProcessSongAsync(song.Id));

        db.ChangeTracker.Clear();
        var saved = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync(s => s.Id == song.Id);
        Assert.Equal(2, retryCalls);
        Assert.Equal("SpotifyAPI", saved.MatchedBy);
        if (status == EnrichmentStatus.Matched)
            Assert.Equal("Some Album", saved.Album);
        Assert.Equal(0.99, saved.MatchConfidence);
    }

    [Fact]
    public async Task ProcessSong_MatchedSongFlippedToPending_SameVerdict_IsMatchedAgain()
    {
        // The refresh sweep flips a song to Pending when a provider is switched on; a new provider that
        // adds nothing leaves the verdict as it was, which must still bring the song back to Matched.
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Some Artist", title: "Some Song");
        await db.SaveChangesAsync();
        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db,
            [AgreeingProvider("AcoustID", 100, year: 2018), AgreeingProvider("SpotifyAPI", 200, year: 2018)], opts);
        Assert.Equal(EnrichmentOutcome.Matched, await orchestrator.ProcessSongAsync(song.Id));

        song.EnrichmentStatus = EnrichmentStatus.Pending;
        await db.SaveChangesAsync();

        Assert.Equal(EnrichmentOutcome.Matched, await orchestrator.ProcessSongAsync(song.Id));
        Assert.Equal(EnrichmentStatus.Matched, song.EnrichmentStatus);
    }

    private static StubEnrichmentProvider AgreeingProvider(string name, int priority, int year) =>
        new(name, priority, canHandle: _ => true,
            enrich: _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(new EnrichmentProviderResult(
                "Some Artist", "Some Artist", "Some Song", year, 3, "mb-1", null, null, null, null,
                name, 0.9, [], EnrichmentStatus.Matched, Album: "Some Album"))));

    private static MusicHoarderDbContext CreateDbWithRebuildInterceptor()
    {
        var interceptor = new MusicHoarder.Api.Persistence.Interceptors.RebuildOnMetadataChangeInterceptor(
            new FixedOptionsMonitor(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = "/dest",
                AutoStartPipeline = true,
            }));
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(interceptor)
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private sealed class FixedOptionsMonitor(MusicEnricherOptions value) : IOptionsMonitor<MusicEnricherOptions>
    {
        public MusicEnricherOptions CurrentValue { get; } = value;
        public MusicEnricherOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MusicEnricherOptions, string?> listener) => null;
    }

    // --- Helpers ---

    private static SongMetadata CreateSongWithAttempts(
        params (EnrichmentProvider Provider, ProviderAttemptStatus Status)[] attempts)
    {
        var song = new SongMetadata
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = "/x.mp3",
            FileName = "x.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = EnrichmentStatus.Pending,
        };
        foreach (var (provider, status) in attempts)
        {
            song.ProviderAttempts.Add(new SongProviderAttempt
            {
                Provider = provider,
                Status = status,
                AttemptedAtUtc = DateTime.UtcNow,
            });
        }
        return song;
    }

    private static SongMetadata CreateSongWithCandidate(
        EnrichmentProvider provider, EnrichmentProviderResult candidate)
    {
        var song = CreateSongWithAttempts();
        AddCandidate(song, provider, candidate);
        return song;
    }

    private static void AddCandidate(
        SongMetadata song, EnrichmentProvider provider, EnrichmentProviderResult candidate)
    {
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = provider,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = JsonSerializer.Serialize(candidate),
        });
    }

    private static SongMetadata AddPendingSong(
        MusicHoarderDbContext db,
        string artist = "Artist",
        string title = "Title",
        string fingerprint = "fp-abc123")
    {
        var song = new SongMetadata
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = $"/source/{Guid.NewGuid():N}.mp3",
            FileName = $"{title}.mp3",
            Extension = ".mp3",
            FileSizeBytes = 5_000_000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = artist,
            Title = title,
            Fingerprint = fingerprint,
            DurationSeconds = 240,
            DurationMs = 240_000,
            EnrichmentStatus = EnrichmentStatus.Pending,
        };
        db.Songs.Add(song);
        return song;
    }

    private static MusicHoarderDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private static IOptions<MusicEnricherOptions> CreateOptions()
    {
        return Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            EnrichmentWorkerConcurrency = 1,
            EnableAcoustIdProvider = true,
            EnableMusicBrainzWebProvider = false,
            EnableSpotifyApiProvider = false,
            EnableTrackerProvider = false,
            EnableGeniusLyrics = true,
        });
    }

    private static StubLrcLibService LrcLibAnswering(LyricsResult? answer) =>
        new(_ => Task.FromResult(answer));

    private static StubAppleService AppleAnswering(LyricsResult? answer) =>
        new(_ => Task.FromResult(answer));

    private static async Task<(SongMetadata Song, StubAppleService Apple, StubGeniusService Genius)> FetchWith(
        LyricsResult? lrcLib, LyricsResult? apple, LyricsResult? genius = null, bool appleEnabled = true)
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var opts = CreateOptions();
        opts.Value.EnableAppleMusicLyrics = appleEnabled;
        var appleStub = AppleAnswering(apple);
        var geniusStub = new StubGeniusService(_ => Task.FromResult(genius));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], opts, LrcLibAnswering(lrcLib), geniusStub, appleStub);

        await orchestrator.FetchLyricsForSongAsync(song.Id);

        return (await db.Songs.SingleAsync(), appleStub, geniusStub);
    }

    [Fact]
    public async Task FetchLyrics_LrclibSynced_WinsWithoutAskingApple()
    {
        var (song, apple, genius) = await FetchWith(
            new LyricsResult("[00:01.00]Hello", "Hello", false, LrclibId: 7), AppleLyrics(synced: true));

        Assert.Equal(0, apple.CallCount);
        Assert.Equal(0, genius.CallCount);
        Assert.Equal(LyricsOrigin.Lrclib, song.LyricsOrigin);
        Assert.Equal("[00:01.00]Hello", song.SyncedLyrics);
    }

    [Fact]
    public async Task FetchLyrics_LrclibInstrumental_WinsWithoutAskingApple()
    {
        var (song, apple, _) = await FetchWith(new LyricsResult(null, null, true, LrclibId: 7), AppleLyrics(synced: true));

        Assert.Equal(0, apple.CallCount);
        Assert.Equal(LyricsStatus.Instrumental, song.LyricsStatus);
    }

    [Fact]
    public async Task FetchLyrics_LrclibPlainAndAppleSynced_TakesApple()
    {
        var (song, apple, genius) = await FetchWith(
            new LyricsResult(null, "Hello", false, LrclibId: 7), AppleLyrics(synced: true));

        Assert.Equal(1, apple.CallCount);
        Assert.Equal(0, genius.CallCount);
        Assert.Equal(LyricsOrigin.AppleMusic, song.LyricsOrigin);
        Assert.Equal("[00:01.00]Apple words", song.SyncedLyrics);
        Assert.Equal("Apple words", song.PlainLyrics);
    }

    [Fact]
    public async Task FetchLyrics_LrclibPlainAndApplePlain_KeepsLrclib()
    {
        var (song, _, genius) = await FetchWith(
            new LyricsResult(null, "Hello", false, LrclibId: 7), AppleLyrics(synced: false));

        Assert.Equal(0, genius.CallCount);
        Assert.Equal(LyricsOrigin.Lrclib, song.LyricsOrigin);
        Assert.Equal("Hello", song.PlainLyrics);
    }

    [Fact]
    public async Task FetchLyrics_NothingFromLrclibAndApplePlain_TakesAppleWithoutAskingGenius()
    {
        var (song, _, genius) = await FetchWith(null, AppleLyrics(synced: false), GeniusLyrics());

        Assert.Equal(0, genius.CallCount);
        Assert.Equal(LyricsOrigin.AppleMusic, song.LyricsOrigin);
        Assert.Equal("Apple words", song.PlainLyrics);
        Assert.Null(song.SyncedLyrics);
    }

    [Fact]
    public async Task FetchLyrics_AppleDisabled_BehavesAsBefore()
    {
        var (song, apple, genius) = await FetchWith(null, AppleLyrics(synced: true), GeniusLyrics(), appleEnabled: false);

        Assert.Equal(0, apple.CallCount);
        Assert.Equal(1, genius.CallCount);
        Assert.Equal(LyricsOrigin.Genius, song.LyricsOrigin);
    }

    [Fact]
    public async Task FetchLyrics_AppleHasNothing_FallsThroughToGenius()
    {
        var (song, apple, genius) = await FetchWith(null, null, GeniusLyrics());

        Assert.Equal(1, apple.CallCount);
        Assert.Equal(1, genius.CallCount);
        Assert.Equal(LyricsOrigin.Genius, song.LyricsOrigin);
    }

    [Fact]
    public async Task RecheckLyrics_LrclibPlainSong_IsUpgradedToAppleSynced()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Hello", false, lrclibId: 7);
        await db.SaveChangesAsync();

        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: LrcLibAnswering(new LyricsResult(null, "Hello", false, LrclibId: 7)),
            appleService: AppleAnswering(AppleLyrics(synced: true)));

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(LyricsOrigin.AppleMusic, updated.LyricsOrigin);
        Assert.Equal("[00:01.00]Apple words", updated.SyncedLyrics);
    }

    [Fact]
    public async Task RecheckLyrics_GeniusPlainSong_IsReplacedByApplePlain()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Scheisse", false, origin: LyricsOrigin.Genius, geniusSongId: 4242);
        await db.SaveChangesAsync();

        var genius = new StubGeniusService(_ => Task.FromResult<LyricsResult?>(GeniusLyrics()));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: LrcLibAnswering(null), geniusService: genius,
            appleService: AppleAnswering(AppleLyrics(synced: false)));

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(LyricsOrigin.AppleMusic, updated.LyricsOrigin);
        Assert.Equal("Apple words", updated.PlainLyrics);
        Assert.Null(updated.GeniusSongId);
        Assert.Equal(0, genius.CallCount);
    }

    [Fact]
    public async Task RecheckLyrics_PlainSong_AsksAppleWhenLrclibReturnsInstrumental()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.ApplyLyricsResult(null, "Held plain words", false, origin: LyricsOrigin.Genius, geniusSongId: 4242);
        await db.SaveChangesAsync();

        var apple = AppleAnswering(AppleLyrics(synced: true));
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: LrcLibAnswering(new LyricsResult(null, null, IsInstrumental: true, LrclibId: 9)),
            appleService: apple);

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(1, apple.CallCount);
        Assert.Equal(LyricsOrigin.AppleMusic, updated.LyricsOrigin);
        Assert.Equal("[00:01.00]Apple words", updated.SyncedLyrics);
    }

    [Fact]
    public async Task RecheckLyrics_LrclibPlainWithMismatchedDuration_UpgradesToAppleSyncedWithoutStaleSuspectVerdict()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db);
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.DurationSeconds = 200;
        song.ApplyLyricsResult(null, "Hello", false, lrclibId: 7, lrclibDuration: 260.0);
        await db.SaveChangesAsync();

        var appleResult = new LyricsResult(
            "[00:10.00]Line one\n[01:00.00]Line two\n[02:40.00]Line three",
            "Line one\nLine two\nLine three",
            false,
            DurationSeconds: null,
            Origin: LyricsOrigin.AppleMusic);
        var orchestrator = CreateOrchestratorWithProviders(
            db, [], lrcLibService: LrcLibAnswering(null), appleService: AppleAnswering(appleResult));

        Assert.True(await orchestrator.RecheckLyricsForSongAsync(song.Id, force: true));

        var updated = await db.Songs.SingleAsync();
        Assert.Equal(LyricsOrigin.AppleMusic, updated.LyricsOrigin);
        Assert.Null(updated.LrclibDurationSeconds);
        Assert.NotEqual(LyricsSyncStatus.Suspect, updated.LyricsSyncStatus);
    }

    [Fact]
    public async Task ProcessSong_MultipleProviders_RunConcurrentlyWithOverlap()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Juice WRLD", title: "Lucid Dreams");
        await db.SaveChangesAsync();

        var acoustIdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spotifyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                acoustIdEntered.TrySetResult();
                await spotifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Juice WRLD", "Juice WRLD", "Lucid Dreams", null, null,
                    "mb-123", null, null, "acoust-123", null, "AcoustID", 0.85, [], EnrichmentStatus.Matched));
            });
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                spotifyEntered.TrySetResult();
                await acoustIdEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Juice WRLD", "Juice WRLD", "Lucid Dreams", 2018, null,
                    null, null, "spotify-xyz", null, "USUM71807062", "SpotifyAPI", 0.85, [], EnrichmentStatus.Matched));
            });

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);
        var updated = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.Equal(2, updated.ProviderAttempts.Count);
        Assert.Equal("spotify-xyz", updated.SpotifyId);
    }

    [Fact]
    public async Task ProcessSong_MultipleProviders_RunConcurrently()
    {
        await using var db = CreateDb();
        var song = AddPendingSong(db, artist: "Daft Punk", title: "One More Time");
        await db.SaveChangesAsync();

        // Each provider waits until all three are running at once. Only concurrent execution gets
        // there; run one after another, the first waits out the timeout alone. No wall-clock bound,
        // so a slow CI runner cannot fail it.
        const int providerCount = 3;
        var arrived = 0;
        var waitedAlone = false;
        var allRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WaitForAllProviders(CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrived) == providerCount) allRunning.TrySetResult();
            try
            {
                await allRunning.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (TimeoutException)
            {
                // Serial execution: fall through so the assertion below reports it.
                waitedAlone = true;
            }
        }
        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                await WaitForAllProviders(ct);
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Daft Punk", "Daft Punk", "One More Time", null, null,
                    "mb-1", null, null, "ac-1", null, "AcoustID", 0.90, [], EnrichmentStatus.Matched));
            });
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                await WaitForAllProviders(ct);
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Daft Punk", "Daft Punk", "One More Time", 2000, null,
                    null, null, "sp-1", null, null, "SpotifyAPI", 0.90, [], EnrichmentStatus.Matched));
            });
        var deezer = new StubEnrichmentProvider("Deezer", 250,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                await WaitForAllProviders(ct);
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Daft Punk", "Daft Punk", "One More Time", 2000, null,
                    null, null, null, null, null, "Deezer", 0.90, [], EnrichmentStatus.Matched));
            });

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        opts.Value.EnableDeezerProvider = true;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify, deezer], opts);

        var outcome = await orchestrator.ProcessSongAsync(song.Id);

        Assert.Equal(EnrichmentOutcome.Matched, outcome);
        Assert.False(waitedAlone, $"Expected all {providerCount} providers to run at the same time, but they ran one after another.");
    }

    [Fact]
    public async Task ProcessSong_ConcurrentProviderException_IsolatesFailureAndPreservesProviderOrder()
    {
        await using var db = CreateDb();
        var song1 = AddPendingSong(db, artist: "Artist", title: "Title");
        var song2 = AddPendingSong(db, artist: "Other Artist", title: "Other Title");
        await db.SaveChangesAsync();

        // Part 1: one provider throws while siblings succeed concurrently.
        var failingAcoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                await Task.Delay(40, ct);
                throw new HttpRequestException("acoustid down");
            });
        var matchingSpotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                await Task.Delay(20, ct);
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Artist", "Artist", "Title", 2024, null,
                    null, null, "sp-ok", null, null, "SpotifyAPI", 0.93, [], EnrichmentStatus.Matched));
            });
        var matchingDeezer = new StubEnrichmentProvider("Deezer", 250,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                await Task.Delay(10, ct);
                return new ProviderMatched(new EnrichmentProviderResult(
                    "Artist", "Artist", "Title", 2024, null,
                    null, null, null, null, null, "Deezer", 0.91, [], EnrichmentStatus.Matched));
            });

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        opts.Value.EnableDeezerProvider = true;
        var orchestrator1 = CreateOrchestratorWithProviders(db, [failingAcoustId, matchingSpotify, matchingDeezer], opts);

        var outcome1 = await orchestrator1.ProcessSongAsync(song1.Id);
        var updated1 = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync(s => s.Id == song1.Id);

        Assert.Equal(EnrichmentOutcome.Matched, outcome1);
        Assert.Equal("sp-ok", updated1.SpotifyId);
        Assert.Equal(
            [EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI, EnrichmentProvider.Deezer],
            updated1.ProviderAttempts.Select(a => a.Provider).ToList());
        var acoustAttempt = updated1.ProviderAttempts.Single(a => a.Provider == EnrichmentProvider.AcoustID);
        Assert.Equal(ProviderAttemptStatus.Failed, acoustAttempt.Status);
        Assert.Equal("acoustid down", acoustAttempt.Error);

        // Part 2: all providers fail in reverse completion order; ApplyConsensus still picks the first provider's error.
        var slowFirstFailure = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: async (_, ct) =>
            {
                await Task.Delay(60, ct);
                throw new InvalidOperationException("first-provider-error");
            });
        var fastSecondFailure = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: (_, _) => Task.FromException<ProviderOutcome>(new InvalidOperationException("second-provider-error")));

        var opts2 = CreateOptions();
        opts2.Value.EnableSpotifyApiProvider = true;
        var orchestrator2 = CreateOrchestratorWithProviders(db, [slowFirstFailure, fastSecondFailure], opts2);

        var outcome2 = await orchestrator2.ProcessSongAsync(song2.Id);
        var updated2 = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync(s => s.Id == song2.Id);

        Assert.Equal(EnrichmentOutcome.Failed, outcome2);
        Assert.Equal("first-provider-error", updated2.EnrichmentError);
        Assert.Equal(
            [EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI],
            updated2.ProviderAttempts.Select(a => a.Provider).ToList());
    }

    [Fact]
    public async Task ProcessSong_CancelledMidRun_AwaitsStartedProvidersAndReleasesSemaphores()
    {
        await using var db = CreateDb();
        var song1 = AddPendingSong(db, artist: "Artist 1", title: "Title 1");
        var song2 = AddPendingSong(db, artist: "Artist 2", title: "Title 2");
        await db.SaveChangesAsync();

        var acoustIdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spotifyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acoustIdExited = 0;
        var spotifyExited = 0;

        var acoustId = new StubEnrichmentProvider("AcoustID", 100,
            canHandle: _ => true,
            enrich: async (s, ct) =>
            {
                if (s.Id == song1.Id)
                {
                    acoustIdStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref acoustIdExited, 1);
                    }
                }

                return new ProviderMatched(new EnrichmentProviderResult(
                    "Artist 2", "Artist 2", "Title 2", null, null,
                    "mb-2", null, null, "ac-2", null, "AcoustID", 0.95, [], EnrichmentStatus.Matched));
            });
        var spotify = new StubEnrichmentProvider("SpotifyAPI", 200,
            canHandle: _ => true,
            enrich: async (s, ct) =>
            {
                if (s.Id == song1.Id)
                {
                    spotifyStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref spotifyExited, 1);
                    }
                }

                return new ProviderMatched(new EnrichmentProviderResult(
                    "Artist 2", "Artist 2", "Title 2", 2024, null,
                    null, null, "sp-2", null, null, "SpotifyAPI", 0.95, [], EnrichmentStatus.Matched));
            });

        var opts = CreateOptions();
        opts.Value.EnableSpotifyApiProvider = true;
        opts.Value.AcoustIdConcurrency = 1;
        opts.Value.SpotifyApiConcurrency = 1;
        var orchestrator = CreateOrchestratorWithProviders(db, [acoustId, spotify], opts);

        using var cts = new CancellationTokenSource();
        var cancelledRun = orchestrator.ProcessSongAsync(song1.Id, cts.Token);

        await Task.WhenAll(acoustIdStarted.Task, spotifyStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRun);
        Assert.Equal(1, Volatile.Read(ref acoustIdExited));
        Assert.Equal(1, Volatile.Read(ref spotifyExited));

        // Both per-provider semaphores (capacity 1) must have been released so the next song succeeds without deadlocking.
        var followUpOutcome = await orchestrator.ProcessSongAsync(song2.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnrichmentOutcome.Matched, followUpOutcome);
    }

    private static EnrichmentOrchestrator CreateOrchestrator(
        MusicHoarderDbContext db,
        IAcoustIdService acoustIdService,
        ILrcLibService? lrcLibService = null)
    {
        var opts = CreateOptions();
        var matchValidator = new AcoustIdMatchValidator();
        var scopeFactory = new OrchestratorScopeFactory(db);

        var acoustIdProvider = new AcoustIdEnrichmentProvider(
            acoustIdService, matchValidator,
            NullLogger<AcoustIdEnrichmentProvider>.Instance);

        IEnrichmentProvider[] providerList = [acoustIdProvider];
        var registry = CreateProviderRegistry(providerList, opts.Value);
        var lyricsFetcher = CreateLyricsFetcher(
            registry,
            lrcLibService ?? new NoOpLrcLibService(),
            new StubAppleService(_ => Task.FromResult<LyricsResult?>(null)),
            new StubGeniusService(_ => Task.FromResult<LyricsResult?>(null)));

        return new EnrichmentOrchestrator(
            scopeFactory,
            providerList,
            opts,
            TestPipelineMetrics.Create(),
            NullLogger<EnrichmentOrchestrator>.Instance,
            registry,
            lyricsFetcher);
    }

    private static EnrichmentOrchestrator CreateOrchestratorWithProviders(
        MusicHoarderDbContext db,
        IEnrichmentProvider[] providerList,
        IOptions<MusicEnricherOptions>? opts = null,
        ILrcLibService? lrcLibService = null,
        IGeniusLyricsService? geniusService = null,
        IAppleMusicLyricsService? appleService = null)
    {
        opts ??= CreateOptions();
        var scopeFactory = new OrchestratorScopeFactory(db);
        var registry = CreateProviderRegistry(providerList, opts.Value);
        var lyricsFetcher = CreateLyricsFetcher(
            registry,
            lrcLibService ?? new NoOpLrcLibService(),
            appleService ?? new StubAppleService(_ => Task.FromResult<LyricsResult?>(null)),
            geniusService ?? new StubGeniusService(_ => Task.FromResult<LyricsResult?>(null)));

        return new EnrichmentOrchestrator(
            scopeFactory,
            providerList,
            opts,
            TestPipelineMetrics.Create(),
            NullLogger<EnrichmentOrchestrator>.Instance,
            registry,
            lyricsFetcher);
    }

    private static StaticProviderRegistry CreateProviderRegistry(
        IEnrichmentProvider[] providers,
        MusicEnricherOptions opts)
    {
        var registry = new StaticProviderRegistry()
            .Register(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, 100, true)
            .Register(ProviderModuleIds.LyricsAppleMusic, ProviderCategory.Lyrics, 200, opts.EnableAppleMusicLyrics)
            .Register(ProviderModuleIds.LyricsGenius, ProviderCategory.Lyrics, 300, opts.EnableGeniusLyrics);

        foreach (var provider in providers)
        {
            var enabled = provider.Name switch
            {
                "AcoustID" => opts.EnableAcoustIdProvider,
                "MusicBrainzWeb" => opts.EnableMusicBrainzWebProvider,
                "SpotifyAPI" => opts.EnableSpotifyApiProvider,
                "Tracker" => opts.EnableTrackerProvider,
                "Deezer" => opts.EnableDeezerProvider,
                "AppleMusic" => opts.EnableAppleMusicProvider,
                "YeTracker" => opts.EnableYeTrackerProvider,
                _ => true,
            };
            registry.Register(provider.ModuleId, ProviderCategory.Enrichment, provider.Priority, enabled);
        }

        return registry;
    }

    private static LyricsFetcher CreateLyricsFetcher(
        IProviderRegistry registry,
        ILrcLibService lrcLibService,
        IAppleMusicLyricsService appleService,
        IGeniusLyricsService geniusService) =>
        new(
            [
                new LrcLibLyricsProvider(lrcLibService),
                new AppleMusicLyricsProvider(appleService),
                new GeniusLyricsProvider(geniusService),
            ],
            registry);

    internal sealed class StubAcoustIdService(
        Func<string, Task<AcoustIdMatch?>> handler) : IAcoustIdService
    {
        public Task<AcoustIdMatch?> LookupAsync(string fingerprint, int durationSeconds, CancellationToken ct = default)
            => handler(fingerprint);
    }

    private sealed class NoOpLrcLibService : ILrcLibService
    {
        public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default)
            => Task.FromResult<LyricsResult?>(null);
    }

    private sealed class StubGeniusService(
        Func<SongMetadata, Task<LyricsResult?>> handler) : IGeniusLyricsService
    {
        public int CallCount { get; private set; }

        public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default)
        {
            CallCount++;
            return handler(song);
        }
    }

    private sealed class StubAppleService(
        Func<SongMetadata, Task<LyricsResult?>> handler) : IAppleMusicLyricsService
    {
        public int CallCount { get; private set; }

        public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default)
        {
            CallCount++;
            return handler(song);
        }
    }

    private static LyricsResult AppleLyrics(bool synced) =>
        new(synced ? "[00:01.00]Apple words" : null, "Apple words", false, Origin: LyricsOrigin.AppleMusic);

    private static LyricsResult GeniusLyrics() =>
        new(null, "Scheisse\nEyo, Gubes", false, Origin: LyricsOrigin.Genius, GeniusSongId: 4242);

    private sealed class StubLrcLibService(
        Func<SongMetadata, Task<LyricsResult?>> handler) : ILrcLibService
    {
        public int CallCount { get; private set; }

        public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default)
        {
            CallCount++;
            return handler(song);
        }
    }

    internal sealed class StubEnrichmentProvider(
        string name,
        int priority,
        Func<SongMetadata, bool> canHandle,
        Func<SongMetadata, CancellationToken, Task<ProviderOutcome>> enrich) : IEnrichmentProvider
    {
        public StubEnrichmentProvider(
            string name,
            int priority,
            Func<SongMetadata, bool> canHandle,
            Func<SongMetadata, Task<ProviderOutcome>> enrich)
            : this(name, priority, canHandle, (song, _) => enrich(song))
        {
        }

        public string Name => name;
        public int Priority => priority;
        public bool CanHandle(SongMetadata song) => canHandle(song);
        public Task<ProviderOutcome> TryEnrichAsync(SongMetadata song, CancellationToken ct = default)
            => enrich(song, ct);
    }

    private sealed class OrchestratorScopeFactory(
        MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() =>
            new SimpleScope(new SimpleServiceProvider(db));
    }

    private sealed class SimpleScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;
        public void Dispose() { }
    }

    private sealed class SimpleServiceProvider(
        MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(MusicHoarderDbContext)) return db;
            return null;
        }
    }
}
