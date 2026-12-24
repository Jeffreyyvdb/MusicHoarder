using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Library;

internal static class TestReplacedState
{
    public static ReplacedSongState For(
        MusicHoarderDbContext db, RecordingNavidromeEnqueuer? navidrome = null, RecordingSpotifyLikeTrigger? spotify = null,
        SpotifyLikeSweepGate? gate = null) =>
        new(db, navidrome ?? new(), new RecordingTrackSyncEnqueuer(), spotify ?? new(), gate ?? new(),
            new LibraryPlaylistExportQueue(), NullLogger<ReplacedSongState>.Instance);
}
