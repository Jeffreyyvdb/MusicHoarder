using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryBuildQueryPropertyTests
{
    private static readonly DateTime Cutoff = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private enum Pending { Fresh, FailedOnce, ForcedRetag, DoneWithoutDestination }

    private static readonly Gen<SongMetadata> Buildable = Gen.Select(
        Gen.Enum<Pending>(), Gen.Bool, Gen.Int[1, 20], (shape, needsReview, track) =>
        {
            var song = Song(needsReview ? EnrichmentStatus.NeedsReview : EnrichmentStatus.Matched, track);
            switch (shape)
            {
                case Pending.FailedOnce:
                    song.MarkBuildFailed("locked");
                    break;
                case Pending.ForcedRetag:
                    song.MarkBuildDone($"/dest/A/B/{track:00} - T.mp3");
                    song.RequeueForRetag();
                    break;
                case Pending.DoneWithoutDestination:
                    song.LibraryBuildStatus = LibraryBuildStatus.Done;
                    break;
            }
            return song;
        });

    [Fact]
    [Trait("Regression", "#242")]
    public void A_track_that_keeps_failing_is_offered_to_the_builder_exactly_max_attempts_times_until_reset()
    {
        Gen.Select(Gen.Int[1, 8], Gen.Int[1, 20]).Sample((maxAttempts, track) =>
        {
            var song = Song(EnrichmentStatus.Matched, track);

            var offered = 0;
            while (IsCandidate(song, maxAttempts) && offered <= maxAttempts)
            {
                offered++;
                song.MarkBuildFailed("un-writable");
            }
            Assert.Equal(maxAttempts, offered);

            song.ResetLibraryBuild();
            Assert.True(IsCandidate(song, maxAttempts));
        });
    }

    [Fact]
    [Trait("Regression", "#213")]
    public void A_demo_owned_row_is_never_picked_up_by_an_all_tenant_sweep()
    {
        var enabled = new[] { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI, EnrichmentProvider.Deezer };
        Buildable.Sample(song =>
        {
            Assert.True(IsCandidate(song, maxAttempts: 5, buildNeedsReview: true));
            Assert.Single(new[] { song }.AsQueryable().WhereMissingEnabledProvider(enabled));

            song.OwnerUserId = WellKnownUsers.DemoId;
            Assert.False(IsCandidate(song, maxAttempts: 5, buildNeedsReview: true));
            Assert.Empty(new[] { song }.AsQueryable().WhereMissingEnabledProvider(enabled));
        });
    }

    [Fact]
    [Trait("Regression", "#210")]
    public void A_fresh_build_waits_for_its_lyrics_until_they_resolve_or_the_wait_runs_out()
    {
        var outcome = Gen.OneOf(LyricsStatus.Fetched, LyricsStatus.Instrumental, LyricsStatus.NotFound, LyricsStatus.Failed);
        Gen.Select(Gen.Int[1, 20], Gen.Int[0, 600], Gen.Int[1, 600], outcome)
            .Sample((track, secondsAfterCutoff, secondsBeforeCutoff, resolved) =>
            {
                var song = Song(EnrichmentStatus.Matched, track);
                song.LyricsStatus = LyricsStatus.NotFetched;
                song.EnrichedAtUtc = Cutoff.AddSeconds(secondsAfterCutoff);
                Assert.False(IsCandidate(song, maxAttempts: 5, lyricsWaitCutoff: Cutoff));

                song.EnrichedAtUtc = Cutoff.AddSeconds(-secondsBeforeCutoff);
                Assert.True(IsCandidate(song, maxAttempts: 5, lyricsWaitCutoff: Cutoff));

                song.EnrichedAtUtc = Cutoff.AddSeconds(secondsAfterCutoff);
                song.LyricsStatus = resolved;
                Assert.True(IsCandidate(song, maxAttempts: 5, lyricsWaitCutoff: Cutoff));
            });
    }

    private static bool IsCandidate(
        SongMetadata song, int maxAttempts, bool buildNeedsReview = false, DateTime? lyricsWaitCutoff = null)
        => LibraryBuildQuery.BuildCandidates(new[] { song }.AsQueryable(), lyricsWaitCutoff, maxAttempts, buildNeedsReview)
            .Any();

    private static SongMetadata Song(EnrichmentStatus status, int track) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/source/{track}.mp3",
        FileName = $"{track}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist",
        Album = "Album",
        Title = $"Track {track}",
        TrackNumber = track,
        EnrichmentStatus = status,
        LyricsStatus = LyricsStatus.Fetched,
    };

    private static readonly Guid[] Owners = [Guid.Parse("11111111-0000-0000-0000-000000000001"), Guid.Parse("11111111-0000-0000-0000-000000000002")];

    private static readonly Gen<string> SourcePath = Gen.Int[0, 5].Select(i => $"/downloads/upgrade-{i}.flac");

    private static readonly Gen<(Guid Owner, string Path)> OwnedPath =
        Gen.Select(Gen.OneOf(Owners), SourcePath);

    private static readonly Gen<(Guid Owner, string Path, UpgradeRequestStatus Status)> Request =
        Gen.Select(Gen.OneOf(Owners), SourcePath, Gen.OneOf(Enum.GetValues<UpgradeRequestStatus>()));

    [Fact]
    [Trait("Regression", "#485")]
    public void An_upgrade_download_awaiting_ingest_is_never_built_and_nothing_else_is_held_back()
    {
        Gen.Select(OwnedPath.Array[1, 6], Request.Array[0, 6]).Sample((songs, requests) =>
        {
            var rows = songs.Select((s, i) => Row(i + 1, s.Owner, s.Path)).ToList();
            var upgradeRequests = requests.Select(r => new UpgradeRequest
            {
                OwnerUserId = r.Owner,
                DownloadedFilePath = r.Path,
                Status = r.Status,
            }).ToList();

            var built = LibraryBuildQuery
                .BuildCandidates(rows.AsQueryable(), null, 5, upgradeRequests: upgradeRequests.AsQueryable(), hostedStorage: true)
                .Select(s => s.Id)
                .ToHashSet();

            foreach (var row in rows)
            {
                var awaitingIngest = requests.Any(r =>
                    r.Status == UpgradeRequestStatus.AwaitingIngest && r.Owner == row.OwnerUserId && r.Path == row.SourcePath);
                Assert.Equal(!awaitingIngest, built.Contains(row.Id));
            }
        });
    }

    private static SongMetadata Row(int id, Guid owner, string sourcePath) => new()
    {
        Id = id,
        OwnerUserId = owner,
        SourcePath = sourcePath,
        FileName = Path.GetFileName(sourcePath),
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist",
        Title = "Title",
        EnrichmentStatus = EnrichmentStatus.Matched,
        LibraryBuildStatus = LibraryBuildStatus.Pending,
    };
}
