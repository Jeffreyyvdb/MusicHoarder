using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// Regression cover for an Inbox approval that could not be undone: the manual-review approve path
/// wrote the reviewer's values straight onto the row without <see cref="SongMetadata.CaptureOriginalMetadata"/>,
/// so a later <see cref="SongMetadata.ResetEnrichment"/> with <c>restoreOriginal</c> had no snapshot to
/// restore and the file's own tags were gone for good.
/// </summary>
public class ManualReviewUndoTests
{
    [Fact]
    public async Task Approve_keeps_a_snapshot_an_earlier_match_already_captured()
    {
        // The snapshot means "the file's own tags", not "whatever the row said last": a song that was
        // matched once and later reset without restoring must still undo to the file's tags.
        await using var db = CreateDb(Guid.NewGuid().ToString("N"));
        var song = NeedsReviewSong();
        song.CaptureOriginalMetadata();
        song.Title = "MITSUBISHI (a provider's spelling)";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        await SongsEndpoints.ManualReviewTrack(song.Id, new ManualReviewRequest("approve", Title: "MITSUBISHI"), db,
            Microsoft.Extensions.Options.Options.Create(new MusicHoarder.Api.Options.MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" }));

        Assert.Equal("MITSUBISHI", song.Title);
        song.ResetEnrichment(restoreOriginal: true, force: true);
        Assert.Equal("mitsubishi (demo)", song.Title);
    }

    private static SongMetadata NeedsReviewSong() => new()
    {
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        SourcePath = $"/source/{Guid.NewGuid():N}.opus",
        FileName = "07 mitsubishi (demo).opus",
        Extension = ".opus",
        FileSizeBytes = 1000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "saint levant",
        Album = "Untitled Demos",
        Title = "mitsubishi (demo)",
        TrackNumber = 7,
        EnrichmentStatus = EnrichmentStatus.NeedsReview,
        MatchedBy = "SpotifyAPI",
        MatchConfidence = 0.6,
    };

    private static MusicHoarderDbContext CreateDb(string name)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new MusicHoarderDbContext(options);
    }
}
