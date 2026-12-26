using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class ManualReviewUndoPropertyTests
{
    private static readonly Gen<string> Text = Gen.String[Gen.Char['a', 'z'], 1, 12];

    private sealed record Tags(string Artist, string? AlbumArtist, string Album, string Title, int? Year, int? Track);

    private static readonly Gen<Tags> AnyTags = Gen.Select(
        Text, Text.Null(0.5), Text, Text, Gen.Int[1950, 2030].Nullable(), Gen.Int[1, 30].Nullable(),
        (artist, albumArtist, album, title, year, track) => new Tags(artist, albumArtist, album, title, year, track));

    [Fact]
    [Trait("Regression", "713b233d")]
    public Task Undoing_an_approval_puts_back_the_files_own_tags_whatever_the_reviewer_wrote() =>
        Gen.Select(AnyTags, AnyTags).SampleAsync(async (original, reviewed) =>
        {
            await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
            var song = new SongMetadata
            {
                OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                SourcePath = "/source/a.opus",
                FileName = "a.opus",
                Extension = ".opus",
                FileSizeBytes = 1000,
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                Artist = original.Artist,
                AlbumArtist = original.AlbumArtist,
                Album = original.Album,
                Title = original.Title,
                Year = original.Year,
                TrackNumber = original.Track,
                EnrichmentStatus = EnrichmentStatus.NeedsReview,
            };
            db.Songs.Add(song);
            await db.SaveChangesAsync();

            await SongsEndpoints.ManualReviewTrack(song.Id, new ManualReviewRequest(
                "approve",
                Artist: reviewed.Artist,
                AlbumArtist: reviewed.AlbumArtist,
                Album: reviewed.Album,
                Title: reviewed.Title,
                Year: reviewed.Year,
                TrackNumber: reviewed.Track), db,
                new MutableOptionsMonitor<MusicHoarder.Api.Options.MusicEnricherOptions>(new MusicHoarder.Api.Options.MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" }));
            song.ResetEnrichment(restoreOriginal: true, force: true);

            Assert.Equal(original, new Tags(song.Artist!, song.AlbumArtist, song.Album!, song.Title!, song.Year, song.TrackNumber));
        });
}
