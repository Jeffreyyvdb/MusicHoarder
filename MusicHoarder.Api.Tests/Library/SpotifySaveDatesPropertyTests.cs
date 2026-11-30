using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Library;

public class SpotifySaveDatesPropertyTests
{
    private static readonly DateTime Start = new(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Gen<DateTime> Day = Gen.Int[0, 2000].Select(d => Start.AddDays(d));

    // A liked-songs cache row: which Spotify track, which song the sweep matched it to (if any), and when it was saved.
    private static readonly Gen<(string TrackId, int? MatchedSongId, DateTime AddedAt)> LikedRow = Gen.Select(
        Gen.OneOf("trackA", "TRACKA", "trackB", "trackC"),
        Gen.Int[1, 3].Nullable(),
        Day);

    [Fact]
    [Trait("Regression", "#395")]
    public Task A_songs_save_date_is_the_earliest_spotify_date_recorded_for_it_by_song_or_by_track_id() =>
        Gen.Select(LikedRow.Array[0, 8], Gen.Int[1, 3], Gen.OneOf<string?>("trackA", "tracka", "trackB", null), Day.Nullable())
            .SampleAsync(async (rows, songId, spotifyId, linkAdded) =>
            {
                var unique = rows.DistinctBy(r => r.TrackId).ToList();
                await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
                db.SpotifyTrackLibraryMatches.AddRange(unique.Select(r => new SpotifyTrackLibraryMatch
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SpotifyTrackId = r.TrackId,
                    MatchedSongId = r.MatchedSongId,
                    SpotifyAddedAtUtc = r.AddedAt,
                    Source = SpotifyLibraryComparisonService.SourceLikedSync,
                    UpdatedAtUtc = Start,
                }));
                await db.SaveChangesAsync();

                var dates = await SpotifySaveDates.LoadAsync(db, CancellationToken.None);

                var recorded = unique
                    .Where(r => r.MatchedSongId == songId
                        || (spotifyId is not null && string.Equals(r.TrackId, spotifyId, StringComparison.OrdinalIgnoreCase)))
                    .Select(r => (DateTime?)r.AddedAt)
                    .Append(linkAdded)
                    .Where(d => d is not null)
                    .ToList();
                Assert.Equal(recorded.Count == 0 ? null : recorded.Min(), dates.SaveDateFor(songId, spotifyId, linkAdded));
            });
}
