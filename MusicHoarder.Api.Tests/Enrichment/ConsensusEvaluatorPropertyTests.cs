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

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(30);
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static readonly EnrichmentProvider[] Pool =
    [
        EnrichmentProvider.AcoustID,
        EnrichmentProvider.MusicBrainzWeb,
        EnrichmentProvider.SpotifyAPI,
        EnrichmentProvider.Deezer,
        EnrichmentProvider.AppleMusic,
    ];

    private static readonly (string Artist, string Title, string Mbid)[] Recordings =
    [
        ("Daft Punk", "One More Time", "mb-1"),
        ("Daft Punk", "Around the World", "mb-2"),
    ];

    private sealed record Answer(ProviderAttemptStatus Status, int Recording, double Confidence, bool RecommendMatched);

    private static readonly Gen<Answer> AnswerGen = Gen.Select(
        Gen.OneOf(ProviderAttemptStatus.Matched, ProviderAttemptStatus.Matched, ProviderAttemptStatus.NoMatch, ProviderAttemptStatus.Failed),
        Gen.Int[0, Recordings.Length - 1],
        Gen.Double[0.6, 0.99],
        Gen.Bool,
        (status, recording, confidence, recommend) => new Answer(status, recording, confidence, recommend));

    // The providers that answered, and the rate-limited one, which is never among them.
    private static readonly Gen<(EnrichmentProvider[] Answered, Answer[] Answers, EnrichmentProvider Limited)> Picture =
        from order in Gen.Shuffle(Pool)
        from count in Gen.Int[1, Pool.Length - 1]
        from answers in AnswerGen.Array[count]
        select (order[..count], answers, order[count]);

    [Fact]
    [Trait("Regression", "#190")]
    public void A_rate_limited_provider_never_unseats_a_match_two_others_corroborate()
    {
        Gen.Select(Picture, Gen.Int[0, 120]).Sample((picture, minutesLimited) =>
        {
            var answered = Song(picture.Answered, picture.Answers);
            var baseline = Evaluate(answered, picture.Answered);
            if (baseline.Status != EnrichmentStatus.Matched || baseline.AgreeingProviders.Count < 2)
                return;

            var limited = Song(picture.Answered, picture.Answers);
            AddRateLimited(limited, picture.Limited, Now - TimeSpan.FromMinutes(minutesLimited));

            Assert.Equal(EnrichmentStatus.Matched, Evaluate(limited, [.. picture.Answered, picture.Limited]).Status);
        });
    }

    [Fact]
    [Trait("Regression", "#190")]
    public void A_rate_limit_older_than_the_deferral_window_never_holds_a_song_in_pending()
    {
        Gen.Select(Picture, Gen.Int[31, 600]).Sample((picture, minutesLimited) =>
        {
            var song = Song(picture.Answered, picture.Answers);
            AddRateLimited(song, picture.Limited, Now - TimeSpan.FromMinutes(minutesLimited));

            Assert.NotEqual(EnrichmentStatus.Pending, Evaluate(song, [.. picture.Answered, picture.Limited]).Status);
        });
    }

    private static ConsensusEvaluator.ConsensusResult Evaluate(SongMetadata song, EnrichmentProvider[] enabled)
        => ConsensusEvaluator.Evaluate(
            song, new HashSet<EnrichmentProvider>(enabled), IdentityMatchOptions.Default,
            utcNow: Now, maxRateLimitDeferral: Window);

    private static SongMetadata Song(EnrichmentProvider[] providers, Answer[] answers)
    {
        var song = new SongMetadata
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = "/x.mp3",
            FileName = "x.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = Now,
            IndexedAtUtc = Now,
            EnrichmentStatus = EnrichmentStatus.Pending,
        };
        for (var i = 0; i < providers.Length; i++)
        {
            var answer = answers[i];
            var (artist, title, mbid) = Recordings[answer.Recording];
            EnrichmentProviderResult? result = answer.Status == ProviderAttemptStatus.Matched
                ? new(artist, artist, title, null, null, mbid, null, null, null, null,
                    providers[i].ToString(), answer.Confidence, [],
                    answer.RecommendMatched ? EnrichmentStatus.Matched : EnrichmentStatus.NeedsReview)
                : null;
            song.ProviderAttempts.Add(new SongProviderAttempt
            {
                Provider = providers[i],
                Status = answer.Status,
                AttemptedAtUtc = Now,
                MatchedDataJson = result is null ? null : JsonSerializer.Serialize(result),
            });
        }
        return song;
    }

    private static void AddRateLimited(SongMetadata song, EnrichmentProvider provider, DateTime since)
        => song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = provider,
            Status = ProviderAttemptStatus.RateLimited,
            AttemptedAtUtc = Now,
            RateLimitedSinceUtc = since,
        });

    private static readonly EnrichmentProvider[] Trackers = [EnrichmentProvider.Tracker, EnrichmentProvider.YeTracker];

    private static readonly Gen<EnrichmentProvider[]> SomeNameBased =
        Gen.Int[0, NameBasedProviders.Length].SelectMany(count => Gen.Shuffle(NameBasedProviders, count));

    private static readonly Gen<EnrichmentProvider[]> SomeTrackers =
        Gen.Int[1, Trackers.Length].SelectMany(count => Gen.Shuffle(Trackers, count));

    private static void AddEmpty(SongMetadata song, EnrichmentProvider provider, ProviderAttemptStatus status)
        => song.ProviderAttempts.Add(new SongProviderAttempt { Provider = provider, Status = status, AttemptedAtUtc = DateTime.UtcNow });

    [Fact]
    [Trait("Regression", "#763")]
    public void A_clean_lone_fingerprint_matches_once_every_applicable_provider_answered_whatever_trackers_are_enabled()
    {
        Gen.Select(NameA, NameA, SomeNameBased, SomeTrackers)
            .Sample((artist, title, nameBased, trackers) =>
            {
                var song = Song();
                Add(song, EnrichmentProvider.AcoustID, Result(artist, title, 0.95, EnrichmentStatus.Matched, mbid: "mb-1"));
                foreach (var provider in nameBased)
                    AddEmpty(song, provider, ProviderAttemptStatus.NoMatch);
                EnrichmentProvider[] applicable = [EnrichmentProvider.AcoustID, .. nameBased];

                var r = ConsensusEvaluator.Evaluate(
                    song, Enabled([.. applicable, .. trackers]), Opts, applicableProviders: Enabled(applicable));

                Assert.Equal(EnrichmentStatus.Matched, r.Status);
            });
    }

    [Fact]
    [Trait("Regression", "#763")]
    public void An_error_from_a_provider_that_no_longer_applies_never_fails_the_song()
    {
        Gen.Select(SomeNameBased, Gen.OneOf(Trackers), Gen.Bool)
            .Sample((nameBased, tracker, trackerApplies) =>
            {
                var song = Song();
                AddEmpty(song, EnrichmentProvider.AcoustID, ProviderAttemptStatus.NoMatch);
                foreach (var provider in nameBased)
                    AddEmpty(song, provider, ProviderAttemptStatus.NoMatch);
                AddEmpty(song, tracker, ProviderAttemptStatus.Failed);
                EnrichmentProvider[] answered = [EnrichmentProvider.AcoustID, .. nameBased];

                var r = ConsensusEvaluator.Evaluate(
                    song, Enabled([.. answered, tracker]), Opts,
                    applicableProviders: trackerApplies ? Enabled([.. answered, tracker]) : Enabled(answered));

                Assert.Equal(trackerApplies ? EnrichmentStatus.Failed : EnrichmentStatus.NeedsReview, r.Status);
            });
    }

    [Fact]
    [Trait("Regression", "#763")]
    public void A_lone_fingerprint_never_retitles_an_untagged_file_whose_path_names_another_song()
    {
        Gen.Select(Gen.Select(NameA, NameA), Gen.Select(NameB, NameB, NameB), Gen.Int[1, 20])
            .Sample((match, path, track) =>
            {
                var song = Song();
                song.SourcePath = $"/source/{path.Item1}/{path.Item2}/{track:00} {path.Item3}.mp3";
                Add(song, EnrichmentProvider.AcoustID, Result(match.Item1, match.Item2, 0.95, EnrichmentStatus.Matched, mbid: "mb-1"));

                var r = ConsensusEvaluator.Evaluate(song, Enabled(EnrichmentProvider.AcoustID), Opts, sourceRoot: "/source");

                Assert.Equal(EnrichmentStatus.NeedsReview, r.Status);
            });
    }

    [Fact]
    [Trait("Regression", "#763")]
    public void A_lone_fingerprint_of_the_song_an_untagged_path_names_matches()
    {
        Gen.Select(NameA, NameA, NameB, Gen.Int[1, 20])
            .Sample((artist, title, album, track) =>
            {
                var song = Song();
                song.SourcePath = $"/source/{artist}/{album}/{track:00} {title}.mp3";
                Add(song, EnrichmentProvider.AcoustID, Result(artist, title, 0.95, EnrichmentStatus.Matched, mbid: "mb-1"));

                var r = ConsensusEvaluator.Evaluate(song, Enabled(EnrichmentProvider.AcoustID), Opts, sourceRoot: "/source");

                Assert.Equal(EnrichmentStatus.Matched, r.Status);
            });
    }
}
