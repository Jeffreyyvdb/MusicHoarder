using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class ManualLockAndCooldownTests
{
    [Fact]
    public void ResetEnrichment_LockedSong_IsNoOp_UnlessForced()
    {
        var song = NewSong();
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.MatchedBy = "SpotifyAPI";
        song.LockManualApproval();

        song.ResetEnrichment(); // not forced

        Assert.Equal(EnrichmentStatus.Matched, song.EnrichmentStatus);
        Assert.Equal("SpotifyAPI", song.MatchedBy);
        Assert.True(song.IsManuallyApproved);
    }

    [Fact]
    public void ResetEnrichment_Forced_ClearsLockAndResets()
    {
        var song = NewSong();
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.MatchedBy = "SpotifyAPI";
        song.LockManualApproval();

        song.ResetEnrichment(restoreOriginal: true, force: true);

        Assert.Equal(EnrichmentStatus.Pending, song.EnrichmentStatus);
        Assert.Null(song.MatchedBy);
        Assert.False(song.IsManuallyApproved);
    }

    private static SongMetadata NewSong() => new()
    {
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        SourcePath = $"/source/{Guid.NewGuid():N}.mp3",
        FileName = "song.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist",
        Title = "Title",
        EnrichmentStatus = EnrichmentStatus.NeedsReview,
    };
}
