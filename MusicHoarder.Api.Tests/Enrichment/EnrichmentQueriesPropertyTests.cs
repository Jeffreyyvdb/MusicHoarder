using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class EnrichmentQueriesPropertyTests
{
    private static readonly Gen<EnrichmentProvider> Provider = Gen.Enum<EnrichmentProvider>();

    private static readonly Gen<(EnrichmentProvider Provider, ProviderAttemptStatus Status, bool Due)> Attempt =
        Gen.Select(Provider, Gen.Enum<ProviderAttemptStatus>(), Gen.Bool);

    private sealed record SongCase(
        bool Deleted, bool Synthetic, bool Demo, bool Locked,
        (EnrichmentProvider Provider, ProviderAttemptStatus Status, bool Due)[] Attempts,
        HashSet<EnrichmentProvider> Applicable);

    private static readonly Gen<SongCase> Song = Gen.Select(
        Gen.Int[0, 5], Gen.Int[0, 5], Gen.Int[0, 5], Gen.Int[0, 5], Attempt.Array[0, 3], Provider.HashSet[0, 5],
        (deleted, synthetic, demo, locked, attempts, applicable) =>
            new SongCase(deleted == 0, synthetic == 0, demo == 0, locked == 0, attempts, applicable));

    private static bool IsDueRetry(ProviderAttemptStatus status, bool due) =>
        due && status is ProviderAttemptStatus.RateLimited or ProviderAttemptStatus.NoMatch or ProviderAttemptStatus.Failed;

    [Fact]
    [Trait("Regression", "#767")]
    public void Only_live_real_unlocked_owner_songs_with_a_due_attempt_from_an_enabled_applicable_provider_are_retried()
    {
        Gen.Select(Song.Array[0, 8], Provider.HashSet[0, 5], Gen.Int[1, 4])
            .Sample((cases, enabled, pageSize) =>
            {
                using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
                var now = DateTime.UtcNow;
                var songs = cases.Select(c => Add(db, c, now)).ToList();
                db.SaveChanges();
                var applicable = songs.Zip(cases).ToDictionary(p => p.First.Id, p => p.Second.Applicable);

                var ids = EnrichmentQueries.RetryableSongIdsAsync(
                        db, new FakeOrchestrator(enabled, applicable), now, ignoreQueryFilters: true, default, pageSize)
                    .GetAwaiter().GetResult();

                var expected = songs.Zip(cases)
                    .Where(p => !p.Second.Deleted && !p.Second.Synthetic && !p.Second.Demo && !p.Second.Locked
                        && p.Second.Attempts.Any(a => IsDueRetry(a.Status, a.Due)
                            && enabled.Contains(a.Provider) && p.Second.Applicable.Contains(a.Provider)))
                    .Select(p => p.First.Id);
                Assert.Equal(expected.Order(), ids.Order());
            });
    }

    private static SongMetadata Add(MusicHoarderDbContext db, SongCase c, DateTime now)
    {
        var song = new SongMetadata
        {
            OwnerUserId = c.Demo ? WellKnownUsers.DemoId : WellKnownUsers.OwnerId,
            SourcePath = $"/source/{Guid.NewGuid():N}.mp3",
            FileName = "song.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1_000,
            LastModifiedUtc = now,
            IndexedAtUtc = now,
            Artist = "Daft Punk",
            Title = "One More Time",
            EnrichmentStatus = EnrichmentStatus.NeedsReview,
            IsSynthetic = c.Synthetic,
            IsManuallyApproved = c.Locked,
            DeletedAtUtc = c.Deleted ? now.AddDays(-1) : null,
        };
        foreach (var (provider, status, due) in c.Attempts)
        {
            song.ProviderAttempts.Add(new SongProviderAttempt
            {
                Provider = provider,
                Status = status,
                AttemptedAtUtc = now.AddDays(-2),
                RetryAfterUtc = status == ProviderAttemptStatus.RateLimited ? now.AddMinutes(due ? -1 : 30) : null,
                NextRetryAfterUtc = status is ProviderAttemptStatus.NoMatch or ProviderAttemptStatus.Failed
                    ? now.AddDays(due ? -1 : 30)
                    : null,
            });
        }
        db.Songs.Add(song);
        return song;
    }

    private sealed class FakeOrchestrator(
        IReadOnlySet<EnrichmentProvider> enabled, Dictionary<int, HashSet<EnrichmentProvider>> applicable) : IEnrichmentOrchestrator
    {
        public Task<IReadOnlySet<EnrichmentProvider>> GetEnabledProviderEnumsAsync(CancellationToken ct = default) =>
            Task.FromResult(enabled);

        public Task<IReadOnlySet<EnrichmentProvider>> GetApplicableProvidersAsync(SongMetadata song, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<EnrichmentProvider>>(applicable[song.Id].Where(enabled.Contains).ToHashSet());

        public Task<EnrichmentOutcome> ProcessSongAsync(int songId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> FetchLyricsForSongAsync(int songId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RecheckLyricsForSongAsync(int songId, bool force = false, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
