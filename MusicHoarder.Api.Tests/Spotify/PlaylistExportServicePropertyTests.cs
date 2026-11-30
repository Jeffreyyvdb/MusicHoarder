using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Spotify;

[Collection(nameof(PlaylistExportService))]
public class PlaylistExportServicePropertyTests
{
    private enum OnSpotify
    {
        Listed,
        UnlistedButFound,
        NotFound,
        LookupFails,
    }

    [Fact]
    [Trait("Regression", "68ca33da")]
    public Task A_synced_playlist_is_dropped_only_when_spotify_answers_that_it_is_not_found() =>
        Gen.OneOf(Enum.GetValues<OnSpotify>()).Array[1, 5].SampleAsync(async states =>
        {
            using var temp = new PlaylistExportServiceTests.TempDir();
            await using var db = PlaylistExportServiceTests.CreateDb();
            for (var i = 0; i < states.Length; i++)
            {
                db.ExportedPlaylists.Add(new ExportedPlaylist
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    Kind = ExportedPlaylistKind.Playlist,
                    SpotifyPlaylistId = $"pl{i}",
                    Name = $"Mix {i}",
                    FilePath = string.Empty,
                    UpdatedAtUtc = DateTime.UtcNow,
                });
            }
            await db.SaveChangesAsync();

            var state = states.Select((s, i) => ($"pl{i}", s)).ToDictionary();
            var api = new PlaylistExportServiceTests.StubApi(
                new SpotifyLikedSongsResponse(0, 0, 50, []),
                playlists: new SpotifyPlaylistsResponse(
                    [.. state.Where(p => p.Value == OnSpotify.Listed).Select(p => Playlist(p.Key))]),
                lookup: id => state[id] switch
                {
                    OnSpotify.UnlistedButFound => new SpotifyPlaylistLookupResult(true, Playlist(id), false, null),
                    OnSpotify.LookupFails => throw new HttpRequestException(
                        "bad gateway", null, System.Net.HttpStatusCode.BadGateway),
                    _ => new SpotifyPlaylistLookupResult(false, null, true, "not found"),
                });

            var result = await PlaylistExportServiceTests.CreateService(db, api, temp.Root).RunExportAsync();
            Assert.True(result.Ran);

            var kept = await db.ExportedPlaylists.IgnoreQueryFilters().Select(e => e.SpotifyPlaylistId).ToListAsync();
            Assert.Equal(
                state.Where(p => p.Value != OnSpotify.NotFound).Select(p => p.Key).Order(),
                kept.Order());
        }, iter: 50, threads: 1); // export runs share a process-wide gate

    private static SpotifyPlaylistItem Playlist(string id) => new(id, $"Mix {id}", null, null, 0, "me");
}
