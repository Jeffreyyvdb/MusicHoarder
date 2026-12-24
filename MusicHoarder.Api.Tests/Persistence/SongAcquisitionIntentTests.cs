using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// The acquisition intent is what "My music" filters on, so it must behave like the other user
/// signals (<c>LikedAtUtc</c>, play counts): survive every enrichment and build operation, and default
/// to "the owner wanted this" for anything that never went through the wishlist.
/// </summary>
public class SongAcquisitionIntentTests
{
    [Fact]
    public void ResetEnrichment_DoesNotClearTheIntent()
    {
        var song = NewSong();
        song.AcquisitionIntent = SongAcquisitionIntent.AlbumFill;

        song.ResetEnrichment(restoreOriginal: true);

        Assert.Equal(SongAcquisitionIntent.AlbumFill, song.AcquisitionIntent);
    }

    private static SongMetadata NewSong() => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = "/src/a.flac",
        FileName = "a.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist",
        Album = "Album",
        Title = "Title",
    };
}
