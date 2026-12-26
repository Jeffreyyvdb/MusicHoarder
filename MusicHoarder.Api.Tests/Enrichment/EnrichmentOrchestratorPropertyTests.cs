using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;
using static MusicHoarder.Api.Tests.Enrichment.EnrichmentOrchestratorTests;

namespace MusicHoarder.Api.Tests.Enrichment;

public class EnrichmentOrchestratorPropertyTests
{
    private static Gen<string> Name(char from, char to) =>
        Gen.String[Gen.Char[from, to], 3, 9].Select(s => char.ToUpperInvariant(s[0]) + s[1..]);

    private static readonly Gen<(string Artist, string Title, string Album)> FileTags =
        Gen.Select(Name('a', 'm'), Name('a', 'm'), Name('a', 'm'));

    private static readonly Gen<EnrichmentProviderResult> ReviewCandidate =
        Gen.Select(Name('n', 'z'), Name('n', 'z'), Name('n', 'z'), Gen.Double[0.0, 1.0],
                Gen.OneOf("artist_mismatch", "title_mismatch", "duration_mismatch").Array[0, 3])
            .Select((artist, title, album, confidence, warnings) => new EnrichmentProviderResult(
                artist, artist, title, 2001, 3, "mb-candidate", "mbrel-candidate", "sp-candidate", "acoust-candidate",
                "USXX10000001", "AcoustID", confidence, [.. warnings.Distinct()], EnrichmentStatus.NeedsReview,
                Album: album));

    [Fact]
    [Trait("Regression", "46527619")]
    public void A_candidate_sent_to_review_never_overwrites_the_songs_own_tags()
    {
        Gen.Select(FileTags, ReviewCandidate)
            .Sample((tags, candidate) =>
            {
                using var db = NewContext();
                var song = AddPendingSong(db, tags.Artist, tags.Title, "fp");
                song.Album = tags.Album;
                db.SaveChanges();

                var fingerprint = new StubEnrichmentProvider("AcoustID", 100, _ => true,
                    _ => Task.FromResult<ProviderOutcome>(new ProviderMatched(candidate)));
                var spotify = new StubEnrichmentProvider("SpotifyAPI", 200, _ => true,
                    _ => Task.FromResult<ProviderOutcome>(new ProviderNoMatch()));

                var options = CreateOptions();
                options.Value.EnableSpotifyApiProvider = true;
                var outcome = CreateOrchestratorWithProviders(db, [fingerprint, spotify], options)
                    .ProcessSongAsync(song.Id).GetAwaiter().GetResult();

                var row = db.Songs.AsNoTracking().Single();
                Assert.Equal(EnrichmentOutcome.NeedsReview, outcome);
                Assert.Equal(tags.Artist, row.Artist);
                Assert.Equal(tags.Title, row.Title);
                Assert.Equal(tags.Album, row.Album);
                Assert.Null(row.MusicBrainzId);
                Assert.Null(row.SpotifyId);
                Assert.Null(row.AcoustIdTrackId);
                Assert.Null(row.Isrc);
                Assert.Null(row.Year);
            }, iter: 40);
    }
}
