using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;
using static MusicHoarder.Api.Tests.Enrichment.EnrichmentOrchestratorTests;

namespace MusicHoarder.Api.Tests.Enrichment;

public class EnrichmentOrchestratorPropertyTests
{
    private static Gen<string> Name(char from, char to) =>
        Gen.String[Gen.Char[from, to], 3, 9].Select(s => char.ToUpperInvariant(s[0]) + s[1..]);

    private static readonly Gen<(string Artist, string Title, string Album)> FileTags =
        Gen.Select(Name('a', 'm'), Name('a', 'm'), Name('a', 'm'));

    private static readonly Gen<EnrichmentProviderResult> ReviewCandidate =
        Gen.Select(Name('n', 'z'), Name('n', 'z'), Name('n', 'z'), Gen.Double[0.0, 1.0],
                Gen.OneOf("artist_mismatch", "title_mismatch", "duration_mismatch").Array[0, 3])
            .Select((artist, title, album, confidence, warnings) => new EnrichmentProviderResult(
                artist, artist, title, 2001, 3, "mb-candidate", "mbrel-candidate", "sp-candidate", "acoust-candidate",
                "USXX10000001", "AcoustID", confidence, [.. warnings.Distinct()], EnrichmentStatus.NeedsReview,
                Album: album));

    [Fact]
    [Trait("Regression", "46527619")]
    public void A_candidate_sent_to_review_never_overwrites_the_songs_own_tags()
    {
        Gen.Select(FileTags, ReviewCandidate)
            .Sample((tags, candidate) =>
            {
                using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                    .Options);
                var song = new SongMetadata
                {
                    OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                    SourcePath = $"/source/{Guid.NewGuid():N}.mp3",
                    FileName = "x.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Artist = tags.Artist,
                    Title = tags.Title,
                    Album = tags.Album,
                    Fingerprint = "fp",
                    DurationSeconds = 240,
                    EnrichmentStatus = EnrichmentStatus.Pending,
                };
                db.Songs.Add(song);
                db.SaveChanges();

                var fingerprint = new StubEnrichmentProvider("AcoustID", 100, _ => true,
                    _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(candidate)));
                var spotify = new StubEnrichmentProvider("SpotifyAPI", 200, _ => true,
                    _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));

                var outcome = Orchestrator(db, fingerprint, spotify).ProcessSongAsync(song.Id).GetAwaiter().GetResult();

                var row = db.Songs.AsNoTracking().Single();
                Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
                Assert.Equal(tags.Artist, row.Artist);
                Assert.Equal(tags.Title, row.Title);
                Assert.Equal(tags.Album, row.Album);
                Assert.Null(row.MusicBrainzId);
                Assert.Null(row.SpotifyId);
                Assert.Null(row.AcoustIdTrackId);
                Assert.Null(row.Isrc);
                Assert.Null(row.Year);
            }, iter: 40);
    }

    private static EnrichmentOrchestrator Orchestrator(MusicHoarderDbContext db, params IEnrichmentProvider[] providers)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            EnrichmentWorkerConcurrency = 1,
            EnableAcoustIdProvider = true,
            EnableMusicBrainzWebProvider = false,
            EnableSpotifyApiProvider = true,
            EnableTrackerProvider = false,
        });
        var o = options.Value;
        return new EnrichmentOrchestrator(
            new SingleContextScopeFactory(db),
            providers,
            new NoLyrics(),
            new NoLyrics(),
            new NoLyrics(),
            options,
            new FixedSettings(new EffectiveSettings(
                o.EnableAcoustIdProvider, o.EnableMusicBrainzWebProvider, o.EnableSpotifyApiProvider,
                o.EnableTrackerProvider, o.EnableDeezerProvider, o.EnableAppleMusicProvider,
                QualityGradingEnabled: false, AutoDownloadWishlist: false, AlbumCompletionEnabled: false,
                ReleaseStagedSourcesEnabled: false, UpdatedAtUtc: null)),
            TestPipelineMetrics.Create(),
            NullLogger<EnrichmentOrchestrator>.Instance);
    }

    private sealed class NoLyrics : ILrcLibService, IGeniusLyricsService, IAppleMusicLyricsService
    {
        public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default) =>
            Task.FromResult<LyricsResult?>(null);
    }

    private sealed class FixedSettings(EffectiveSettings settings) : IRuntimeSettingsService
    {
        public Task<EffectiveSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(settings);
        public Task<EffectiveSettings> UpdateAsync(RuntimeSettingsUpdate update, CancellationToken ct = default) =>
            Task.FromResult(settings);
    }

    private sealed class SingleContextScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
        public void Dispose() { }
    }
}
