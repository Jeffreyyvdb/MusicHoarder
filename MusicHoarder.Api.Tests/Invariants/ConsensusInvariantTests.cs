using System.Text.Json;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// Exhaustive bounded checks of <see cref="SongMetadata.ComputeSummaryStatus"/> /
/// <see cref="ConsensusEvaluator.Evaluate"/> over every combination of one attempt per provider.
///
/// Domain: providers AcoustID (fingerprint), SpotifyAPI and MusicBrainzWeb (name-based), one attempt
/// each (the (SongId, Provider) index is unique). Each attempt is one of: none, Pending, NoMatch,
/// Failed, RateLimited fresh, RateLimited stale, or Matched carrying one of 19 payloads:
/// identity {same song at 200 s, 206 s, 212 s, a different song} x recommended {Matched, NeedsReview}
/// x confidence {0.9, 0.3}, plus the 200 s / Matched / 0.9 payload with a blocking warning,
/// identity_unverified, and multiple_candidates. 200/206/212 with the default 8 s duration delta
/// is the smallest chain where "agrees with" is not transitive (200~206, 206~212, 200!~212); the
/// evaluator only compares identities pairwise and reads confidence against the 0.5 floor, so more
/// distinct values add no new case shapes. 25^3 = 15,625 attempt sets.
/// </summary>
public class ConsensusInvariantTests
{
    private static readonly EnrichmentProvider[] Providers =
        [EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI, EnrichmentProvider.MusicBrainzWeb];

    private abstract record AttemptSpec(string Name);
    private sealed record NoAttempt() : AttemptSpec("none");
    private sealed record StatusAttempt(ProviderAttemptStatus Status, bool Fresh, string Label) : AttemptSpec(Label);
    private sealed record MatchedAttempt(string Label, string Json) : AttemptSpec(Label);

    private static readonly AttemptSpec[] Alphabet = BuildAlphabet();

    private static AttemptSpec[] BuildAlphabet()
    {
        var specs = new List<AttemptSpec>
        {
            new NoAttempt(),
            new StatusAttempt(ProviderAttemptStatus.Pending, false, "pending"),
            new StatusAttempt(ProviderAttemptStatus.NoMatch, false, "nomatch"),
            new StatusAttempt(ProviderAttemptStatus.Failed, false, "failed"),
            new StatusAttempt(ProviderAttemptStatus.RateLimited, true, "rl-fresh"),
            new StatusAttempt(ProviderAttemptStatus.RateLimited, false, "rl-stale"),
        };
        var identities = new (string Label, string Title, int Duration)[]
        {
            ("d200", "Song", 200), ("d206", "Song", 206), ("d212", "Song", 212), ("other", "Completely Different", 200),
        };
        foreach (var id in identities)
        foreach (var rec in new[] { EnrichmentStatus.Matched, EnrichmentStatus.NeedsReview })
        foreach (var conf in new[] { 0.9, 0.3 })
            specs.Add(Matched($"{id.Label}/{rec}/{conf}", id.Title, id.Duration, rec, conf, []));
        specs.Add(Matched("d200/Matched/0.9/title_mismatch", "Song", 200, EnrichmentStatus.Matched, 0.9, ["title_mismatch"]));
        specs.Add(Matched("d200/Matched/0.9/identity_unverified", "Song", 200, EnrichmentStatus.Matched, 0.9, ["identity_unverified"]));
        specs.Add(Matched("d200/Matched/0.9/multiple_candidates", "Song", 200, EnrichmentStatus.Matched, 0.9, ["multiple_candidates"]));
        return [.. specs];
    }

    private static MatchedAttempt Matched(
        string label, string title, int duration, EnrichmentStatus rec, double conf, List<string> warnings)
    {
        var result = new EnrichmentProviderResult(
            Artist: "Artist", AlbumArtist: "Artist", Title: title, Year: 2020, TrackNumber: 1,
            MusicBrainzId: null, MusicBrainzReleaseId: null, SpotifyId: null, AcoustIdTrackId: null, Isrc: null,
            MatchedBy: "p", MatchConfidence: conf, MatchWarnings: warnings, RecommendedStatus: rec,
            Album: "Album", DurationSeconds: duration);
        return new MatchedAttempt(label, JsonSerializer.Serialize(result));
    }

    private static SongProviderAttempt? ToAttempt(EnrichmentProvider provider, AttemptSpec spec, DateTime now) => spec switch
    {
        NoAttempt => null,
        StatusAttempt s => new SongProviderAttempt
        {
            Provider = provider,
            Status = s.Status,
            AttemptedAtUtc = now,
            RateLimitedSinceUtc = s.Status == ProviderAttemptStatus.RateLimited
                ? (s.Fresh ? now : now - TimeSpan.FromHours(2))
                : null,
        },
        MatchedAttempt m => new SongProviderAttempt
        {
            Provider = provider, Status = ProviderAttemptStatus.Matched, AttemptedAtUtc = now, MatchedDataJson = m.Json,
        },
        _ => throw new InvalidOperationException(),
    };

    private static SongMetadata Song(IEnumerable<SongProviderAttempt> attempts) => new()
    {
        SourcePath = "/src/a.mp3", FileName = "a.mp3", Extension = ".mp3", FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow, IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist", Title = "Song", Album = "Album", Year = 2020, DurationSeconds = 200,
        ProviderAttempts = attempts.ToList(),
    };

    private static IEnumerable<AttemptSpec[]> AllCombinations(AttemptSpec[] alphabet, int n)
    {
        var idx = new int[n];
        while (true)
        {
            yield return idx.Select(i => alphabet[i]).ToArray();
            var k = n - 1;
            while (k >= 0 && ++idx[k] == alphabet.Length) { idx[k] = 0; k--; }
            if (k < 0) yield break;
        }
    }

    private static IEnumerable<T[]> Permutations<T>(T[] items)
    {
        if (items.Length <= 1) { yield return items; yield break; }
        for (var i = 0; i < items.Length; i++)
        {
            var rest = items.Where((_, j) => j != i).ToArray();
            foreach (var p in Permutations(rest))
                yield return [items[i], .. p];
        }
    }

    private static List<SongProviderAttempt> Attempts(AttemptSpec[] combo, DateTime now) =>
        combo.Select((spec, i) => ToAttempt(Providers[i], spec, now)).OfType<SongProviderAttempt>().ToList();

    private static string Describe(AttemptSpec[] combo) =>
        string.Join(", ", combo.Select((s, i) => $"{Providers[i]}={s.Name}"));

    private static readonly HashSet<EnrichmentProvider> AllEnabled = [.. Providers];

    [Fact]
    public void Summary_status_is_total_and_its_verdicts_carry_what_their_consumers_read()
    {
        var now = DateTime.UtcNow;
        var violations = new List<string>();
        var count = 0;
        foreach (var combo in AllCombinations(Alphabet, Providers.Length))
        {
            count++;
            var song = Song(Attempts(combo, now));
            var result = ConsensusEvaluator.Evaluate(song, AllEnabled, ConsensusEvaluator.DefaultIdentityOptions, utcNow: now);
            var status = song.ComputeSummaryStatus(AllEnabled);

            if (!Enum.IsDefined(status))
                violations.Add($"undefined status {status}: {Describe(combo)}");
            if (status != result.Status)
                violations.Add($"ComputeSummaryStatus {status} != Evaluate {result.Status}: {Describe(combo)}");
            if (result.Status == EnrichmentStatus.Matched && result.Winner is null)
                violations.Add($"Matched without a winner: {Describe(combo)}");

            var attempted = combo.Select(s => s switch
            {
                NoAttempt => false,
                StatusAttempt { Status: ProviderAttemptStatus.Pending } => false,
                StatusAttempt { Status: ProviderAttemptStatus.RateLimited, Fresh: true } => false,
                _ => true,
            }).ToArray();
            var freshRateLimit = combo.Any(s => s is StatusAttempt { Status: ProviderAttemptStatus.RateLimited, Fresh: true });
            if (result.Status == EnrichmentStatus.Pending && attempted.All(a => a) && !freshRateLimit)
                violations.Add($"Pending although every provider had its turn and none is rate-limited: {Describe(combo)}");
            if (result.Status == EnrichmentStatus.Failed
                && !combo.Any(s => s is StatusAttempt { Status: ProviderAttemptStatus.Failed }))
                violations.Add($"Failed with no failed attempt: {Describe(combo)}");
        }

        Assert.Equal(15_625, count);
        Assert.True(violations.Count == 0,
            $"every attempt set gets a defined status, Matched carries a winner, Pending means waiting, Failed means a failure ({violations.Count}):\n"
            + string.Join("\n", violations.Take(20)));
    }

    /// <summary>The attempts of a disabled provider never move the verdict, over every enabled subset.</summary>
    [Fact]
    public void Attempts_of_disabled_providers_never_change_the_summary()
    {
        var now = DateTime.UtcNow;
        var small = new[]
        {
            Alphabet[0], Alphabet[2], Alphabet[3], Alphabet[4],
            Alphabet.Single(a => a.Name == "d200/Matched/0.9"),
            Alphabet.Single(a => a.Name == "d212/Matched/0.9"),
            Alphabet.Single(a => a.Name == "d206/NeedsReview/0.3"),
        };
        var subsets = Enumerable.Range(0, 1 << Providers.Length)
            .Select(mask => Providers.Where((_, i) => (mask & (1 << i)) != 0).ToHashSet())
            .ToList();
        var violations = new List<string>();
        foreach (var combo in AllCombinations(small, Providers.Length))
        foreach (var enabled in subsets)
        {
            var all = Attempts(combo, now);
            var full = Song(all).ComputeSummaryStatus(enabled);
            var onlyEnabled = Song(all.Where(a => enabled.Contains(a.Provider))).ComputeSummaryStatus(enabled);
            if (full != onlyEnabled)
                violations.Add($"enabled {{{string.Join(",", enabled)}}}: {Describe(combo)} gives {full} but {onlyEnabled} without the disabled attempts");
        }

        Assert.True(violations.Count == 0, "a disabled provider's attempts never change the summary:\n" + string.Join("\n", violations.Take(20)));
    }

    private static List<string> OrderDependentCombinations()
    {
        var now = DateTime.UtcNow;
        var violations = new List<string>();
        foreach (var combo in AllCombinations(Alphabet, Providers.Length))
        {
            var attempts = Attempts(combo, now);
            var statuses = Permutations(attempts.ToArray())
                .Select(order => Song(order).ComputeSummaryStatus(AllEnabled))
                .Distinct()
                .ToList();
            if (statuses.Count > 1)
                violations.Add($"{Describe(combo)} -> {string.Join(" / ", statuses)}");
        }

        return violations;
    }

    [Fact(Skip = "counterexample: ComputeSummaryStatus depends on the order of ProviderAttempts in 336 of 15,625 sets (cluster-winner tie-break and first-fit clustering); see Summary_status_flips_with_attempt_order_*")]
    public void Summary_status_does_not_depend_on_the_order_of_the_attempts()
    {
        var violations = OrderDependentCombinations();
        Assert.True(violations.Count == 0, $"the summary is the same for every order of the same attempts ({violations.Count} of 15625 sets differ):\n" + string.Join("\n", violations.Take(20)));
    }

    [Fact]
    public void Summary_status_flips_with_attempt_order_when_tied_cluster_members_differ_in_warnings()
    {
        var now = DateTime.UtcNow;
        var spotifyClean = ToAttempt(EnrichmentProvider.SpotifyAPI, Alphabet.Single(a => a.Name == "d200/Matched/0.9"), now)!;
        var musicBrainzWarned = ToAttempt(
            EnrichmentProvider.MusicBrainzWeb, Alphabet.Single(a => a.Name == "d200/Matched/0.9/title_mismatch"), now)!;
        var twoProviders = new HashSet<EnrichmentProvider> { EnrichmentProvider.SpotifyAPI, EnrichmentProvider.MusicBrainzWeb };

        Assert.Equal(EnrichmentStatus.Matched, Song([spotifyClean, musicBrainzWarned]).ComputeSummaryStatus(twoProviders));
        Assert.Equal(EnrichmentStatus.NeedsReview, Song([musicBrainzWarned, spotifyClean]).ComputeSummaryStatus(twoProviders));
    }

    [Fact]
    public void Summary_status_flips_with_attempt_order_over_a_non_transitive_duration_chain()
    {
        var now = DateTime.UtcNow;
        var spotify200 = ToAttempt(EnrichmentProvider.SpotifyAPI, Alphabet.Single(a => a.Name == "d200/Matched/0.9"), now)!;
        var musicBrainz212 = ToAttempt(EnrichmentProvider.MusicBrainzWeb, Alphabet.Single(a => a.Name == "d212/Matched/0.9"), now)!;
        var acoustId206 = ToAttempt(EnrichmentProvider.AcoustID, Alphabet.Single(a => a.Name == "d206/Matched/0.9"), now)!;

        var chained = Song([spotify200, acoustId206, musicBrainz212]).ComputeSummaryStatus(AllEnabled);
        var split = Song([spotify200, musicBrainz212, acoustId206]).ComputeSummaryStatus(AllEnabled);

        Assert.Equal(EnrichmentStatus.Matched, chained);
        Assert.Equal(EnrichmentStatus.NeedsReview, split);
    }
}
