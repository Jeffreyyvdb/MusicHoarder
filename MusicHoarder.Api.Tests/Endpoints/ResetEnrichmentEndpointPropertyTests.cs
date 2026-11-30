using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Endpoints;

public class ResetEnrichmentEndpointPropertyTests
{
    private static readonly EnrichmentProvider[] Providers =
        [EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI, EnrichmentProvider.Deezer, EnrichmentProvider.MusicBrainzWeb];

    private static readonly (string Target, EnrichmentStatus? Status)[] Targets =
    [
        ("all", null),
        ("pending", EnrichmentStatus.Pending),
        ("matched", EnrichmentStatus.Matched),
        ("needsReview", EnrichmentStatus.NeedsReview),
        ("failed", EnrichmentStatus.Failed),
    ];

    private sealed record Row(EnrichmentStatus Status, int Attempts);

    private static readonly Gen<Row> RowGen = Gen.Select(
        Gen.OneOf(EnrichmentStatus.Pending, EnrichmentStatus.Matched, EnrichmentStatus.NeedsReview, EnrichmentStatus.Failed),
        Gen.Int[0, Providers.Length],
        (status, attempts) => new Row(status, attempts));

    [Fact]
    [Trait("Regression", "#373")]
    public void Every_song_a_batch_reset_targets_loses_its_provider_attempts_and_is_queued_again()
    {
        Gen.Select(RowGen.Array[1, 6], Gen.Int[0, Targets.Length - 1]).Sample((rows, targetIndex) =>
        {
            var (target, status) = Targets[targetIndex];
            var dbName = Guid.NewGuid().ToString("N");
            var ids = Seed(dbName, rows);

            var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
            using (var db = CreateDb(dbName))
                SongsEndpoints.ResetEnrichmentBatch(new EnrichmentResetRequest(target), db, channel).GetAwaiter().GetResult();

            var queued = new HashSet<int>();
            while (channel.Reader.TryRead(out var id))
                queued.Add(id);

            using var verify = CreateDb(dbName);
            for (var i = 0; i < rows.Length; i++)
            {
                var attempts = verify.SongProviderAttempts.Count(a => a.SongId == ids[i]);
                if (status is null || rows[i].Status == status)
                {
                    Assert.Equal(0, attempts);
                    Assert.Contains(ids[i], queued);
                }
                else
                {
                    Assert.Equal(rows[i].Attempts, attempts);
                    Assert.DoesNotContain(ids[i], queued);
                }
            }
        });
    }

    private static int[] Seed(string dbName, Row[] rows)
    {
        using var seed = CreateDb(dbName);
        var songs = rows.Select((row, i) => new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = $"/source/{i}.opus",
            FileName = $"{i}.opus",
            Extension = ".opus",
            FileSizeBytes = 1000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            Title = $"Song {i}",
            EnrichmentStatus = row.Status,
        }).ToList();
        seed.Songs.AddRange(songs);
        seed.SaveChanges();

        for (var i = 0; i < rows.Length; i++)
        {
            foreach (var provider in Providers.Take(rows[i].Attempts))
            {
                seed.SongProviderAttempts.Add(new SongProviderAttempt
                {
                    SongId = songs[i].Id,
                    Provider = provider,
                    Status = ProviderAttemptStatus.Matched,
                    AttemptedAtUtc = DateTime.UtcNow.AddDays(-20),
                });
            }
        }
        seed.SaveChanges();
        return songs.Select(s => s.Id).ToArray();
    }

    private static MusicHoarderDbContext CreateDb(string name) => new(
        new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(name).Options);
}
