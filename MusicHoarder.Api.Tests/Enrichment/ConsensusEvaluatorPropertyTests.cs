using System.Text.Json;
using CsCheck;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class ConsensusEvaluatorPropertyTests
{
    private static readonly IdentityMatchOptions Opts = IdentityMatchOptions.Default;

    private static readonly EnrichmentProvider[] NameBasedProviders =
    [
        EnrichmentProvider.SpotifyAPI,
        EnrichmentProvider.MusicBrainzWeb,
        EnrichmentProvider.Deezer,
        EnrichmentProvider.AppleMusic,
    ];

    // Two alphabets with no letter in common, so names drawn from different ones never fuzzy-match.
    private static Gen<string> Name(char from, char to) =>
        Gen.String[Gen.Char[from, to], 4, 9].Select(s => char.ToUpperInvariant(s[0]) + s[1..]);

    private static readonly Gen<string> NameA = Name('a', 'm');
    private static readonly Gen<string> NameB = Name('n', 'z');

    private static readonly Gen<EnrichmentProvider[]> TwoNameBased = Gen.Shuffle(NameBasedProviders, 2);

    private static readonly Gen<double> StrongConfidence = Gen.Double[0.6, 1.0];

    private static readonly Gen<string> BlockingWarning = Gen.OneOf(
        "artist_mismatch", "title_mismatch", "version_mismatch", "duration_mismatch", "isrc_mismatch", "artist_unknown");

    [Fact]
    [Trait("Regression", "#128")]
    public void Two_providers_agree_on_a_recording_only_when_their_durations_are_within_the_delta()
    {
        Gen.Select(TwoNameBased, NameA, NameA, Gen.Int[60, 600], Gen.Int[0, 120])
            .Sample((providers, artist, title, duration, delta) =>
            {
                var song = Song();
                Add(song, providers[0], Result(artist, title, 0.9, EnrichmentStatus.Matched, durationSeconds: duration));
                Add(song, providers[1], Result(artist, title, 0.9, EnrichmentStatus.Matched, durationSeconds: duration + delta));

                var r = ConsensusEvaluator.Evaluate(song, Enabled(providers), Opts);

                Assert.Equal(delta <= Opts.DurationDeltaSeconds, r.Status == EnrichmentStatus.Matched);
            });
    }

    [Fact]
    [Trait("Regression", "#126")]
    public void Two_confident_name_based_matches_on_different_songs_go_to_review()
    {
        Gen.Select(TwoNameBased, Gen.Select(NameA, NameA), Gen.Select(NameB, NameB), Gen.Select(StrongConfidence, StrongConfidence))
            .Sample((providers, first, second, confidences) =>
            {
                var song = Song();
                Add(song, providers[0], Result(first.Item1, first.Item2, confidences.Item1, EnrichmentStatus.Matched));
                Add(song, providers[1], Result(second.Item1, second.Item2, confidences.Item2, EnrichmentStatus.Matched));

                var r = ConsensusEvaluator.Evaluate(song, Enabled(providers), Opts);

                Assert.Equal(EnrichmentStatus.NeedsReview, r.Status);
            });
    }

    [Fact]
    [Trait("Regression", "#143")]
    public void A_corroborated_identity_that_contradicts_the_file_goes_to_review()
    {
        Gen.Select(Gen.OneOf(NameBasedProviders), NameA, NameA, BlockingWarning, StrongConfidence)
            .Sample((nameBased, artist, title, warning, confidence) =>
            {
                var song = Song();
                Add(song, EnrichmentProvider.AcoustID,
                    Result(artist, title, confidence, EnrichmentStatus.Matched, mbid: "mb-1", warnings: [warning]));
                Add(song, nameBased,
                    Result(artist, title, confidence, EnrichmentStatus.Matched, mbid: "mb-1", warnings: [warning]));

                var r = ConsensusEvaluator.Evaluate(song, Enabled(EnrichmentProvider.AcoustID, nameBased), Opts);

                Assert.Equal(EnrichmentStatus.NeedsReview, r.Status);
            });
    }

    [Fact]
    [Trait("Regression", "#143")]
    public void A_clean_name_based_dissenter_keeps_a_cluster_from_auto_matching()
    {
        Gen.Select(TwoNameBased, Gen.Select(NameA, NameA), Gen.Select(NameB, NameB), StrongConfidence)
            .Sample((providers, cluster, dissent, confidence) =>
            {
                var song = Song();
                Add(song, EnrichmentProvider.AcoustID,
                    Result(cluster.Item1, cluster.Item2, confidence, EnrichmentStatus.Matched, mbid: "mb-cluster"));
                Add(song, providers[0],
                    Result(cluster.Item1, cluster.Item2, confidence, EnrichmentStatus.Matched, mbid: "mb-cluster"));
                Add(song, providers[1],
                    Result(dissent.Item1, dissent.Item2, confidence, EnrichmentStatus.Matched));

                var r = ConsensusEvaluator.Evaluate(
                    song, Enabled(EnrichmentProvider.AcoustID, providers[0], providers[1]), Opts);

                Assert.Equal(EnrichmentStatus.NeedsReview, r.Status);
            });
    }

    private static SongMetadata Song() => new()
    {
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        SourcePath = "/x.mp3",
        FileName = "x.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        EnrichmentStatus = EnrichmentStatus.Pending,
    };

    private static IReadOnlySet<EnrichmentProvider> Enabled(params EnrichmentProvider[] p) => new HashSet<EnrichmentProvider>(p);

    private static EnrichmentProviderResult Result(
        string artist, string title, double confidence, EnrichmentStatus recommend,
        string? mbid = null, List<string>? warnings = null, int? durationSeconds = null)
        => new(artist, artist, title, null, null, mbid, null, null, null, null,
            "test", confidence, warnings ?? [], recommend, DurationSeconds: durationSeconds);

    private static void Add(SongMetadata song, EnrichmentProvider provider, EnrichmentProviderResult candidate)
        => song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = provider,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = JsonSerializer.Serialize(candidate),
        });
}
