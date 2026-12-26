using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Sharing;

/// <summary>
/// The published surface for a song you do not own, pinned field by field.
///
/// <para>
/// This test exists to fail. When someone adds a column to <see cref="SongMetadata"/> and helpfully
/// threads it through the shared projection, CI stops and makes them say out loud that they meant
/// to publish it to other people's accounts. Update the list only when that is the intent.
/// </para>
/// </summary>
public class SharedProjectionSurfaceTests
{
    /// <summary>Every property a grantee is allowed to receive. Order is irrelevant.</summary>
    private static readonly string[] Allowed =
    [
        "Id", "SourcePath", "FileName", "Extension", "FileSizeBytes",
        "Artist", "Artists", "AlbumArtist", "Album", "Title",
        "Year", "TrackNumber", "DiscNumber", "DurationSeconds", "DurationMs", "Bitrate",
        "ReplayGainTrackGain", "ReplayGainTrackPeak", "ReplayGainAlbumGain", "ReplayGainAlbumPeak",
        "Genre", "ReleaseDate", "OriginalReleaseDate", "Label",
        "MusicBrainzId", "MusicBrainzReleaseId", "Isrc", "SpotifyId",
        "HasCoverArt", "HasSyncedLyrics", "HasPlainLyrics", "IsInstrumental", "HasMusicVideo",
        "AcquiredAtUtc",
        "IsBuilt", "SharedByUserId",
        "LikedAtUtc", "PlayCount", "LastPlayedAtUtc",
    ];

    [Fact]
    public void Shared_song_rows_publish_exactly_the_allowed_fields()
    {
        var actual = typeof(SharedSongRowDto)
            .GetProperties()
            .Select(p => p.Name)
            .Where(n => n != "EqualityContract")
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(Allowed.OrderBy(n => n, StringComparer.Ordinal).ToArray(), actual);
    }
}
