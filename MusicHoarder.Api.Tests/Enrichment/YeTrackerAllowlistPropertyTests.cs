using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class YeTrackerAllowlistPropertyTests
{
    private static readonly Gen<string> Name =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 2, 8], (head, tail) => head + tail);

    private static readonly string[] LongAliases =
        [.. new MusicEnricherOptions().YeTrackerArtistAllowlist.Where(alias => alias.Length >= 5)];

    private static readonly Gen<string> CollabSeparator = Gen.OneOf(", ", " & ", " feat. ", " x ");

    [Fact]
    [Trait("Regression", "#368")]
    public void An_artist_whose_name_only_starts_with_ye_never_opens_the_gate()
    {
        var provider = Create();
        Gen.String[Gen.Char['a', 'z'], 2, 8]
            .Select(tail => "Ye" + tail)
            .Where(artist => !LongAliases.Any(alias => FuzzyTextMatch.Ratio(artist, alias) >= new MusicEnricherOptions().IdentityArtistThreshold))
            .Sample(artist => Assert.False(provider.CanHandle(Song(artist))));
    }

    [Fact]
    [Trait("Regression", "#368")]
    public void Ye_credited_beside_any_other_artist_still_opens_the_gate()
    {
        var provider = Create();
        Gen.Select(CollabSeparator, Name)
            .Sample((separator, other) => Assert.True(provider.CanHandle(Song("Ye" + separator + other))));
    }

    private static YeTrackerEnrichmentProvider Create()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
            EnableYeTrackerProvider = true,
        });
        return new YeTrackerEnrichmentProvider(
            new YeTrackerCatalogService([], options), options, NullLogger<YeTrackerEnrichmentProvider>.Instance);
    }

    private static SongMetadata Song(string artist) => new()
    {
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        SourcePath = "/x.mp3",
        FileName = "x.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = artist,
        Title = "Made It On Our Own",
    };
}
