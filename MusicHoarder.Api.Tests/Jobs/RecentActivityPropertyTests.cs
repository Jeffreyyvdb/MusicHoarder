using CsCheck;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Jobs;

public class RecentActivityPropertyTests
{
    private static readonly DateTime Start = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Gen<DateTime> Moment = Gen.Int[0, 7 * 24 * 60].Select(minutes => Start.AddMinutes(minutes));

    private static readonly Gen<RecentActivityFacts> Song = Gen.Select(
        Gen.Select(Gen.OneOf("Discovery", "Homework", ""), Gen.OneOf("Daft Punk", "Justice"), Gen.OneOf("One More Time", "", "Aerodynamic")),
        Gen.Select(Moment.Nullable(), Moment, Moment.Nullable(), Moment.Nullable()),
        Gen.Select(Gen.Enum<EnrichmentStatus>(), Gen.Enum<LibraryBuildStatus>(), Gen.Bool, Gen.Bool),
        (names, stamps, state) => new RecentActivityFacts(
            0, names.Item3, names.Item2, names.Item2, names.Item1, "0f8fad5bd9cb469fa16570867728950e.opus",
            stamps.Item1, stamps.Item2, stamps.Item3, stamps.Item3, stamps.Item4, stamps.Item4,
            state.Item1, state.Item2, InLibrary: state.Item3, WasEverBuilt: state.Item3 || state.Item4));

    private static readonly Gen<RecentActivityFacts[]> Library =
        Song.Array[0, 12].Select(songs => songs.Select((s, i) => s with { Id = i + 1 }).ToArray());

    [Fact]
    [Trait("Regression", "#683")]
    public void Re_tagging_or_re_matching_a_song_the_user_already_has_changes_no_event()
    {
        Gen.Select(Library, Gen.Int[1, 600].Array[12])
            .Sample((songs, laterMinutes) =>
            {
                var housekept = songs
                    .Select((s, i) => s.WasEverBuilt
                        && s.EnrichmentStatus == EnrichmentStatus.Matched
                        && s.LibraryBuildStatus != LibraryBuildStatus.Failed
                            ? s with
                            {
                                EnrichedAtUtc = (s.EnrichedAtUtc ?? s.IndexedAtUtc).AddMinutes(laterMinutes[i]),
                                EnrichmentLastAttemptedAtUtc = (s.EnrichedAtUtc ?? s.IndexedAtUtc).AddMinutes(laterMinutes[i]),
                                LibraryBuildLastAttemptedAtUtc = (s.LibraryBuildLastAttemptedAtUtc ?? s.IndexedAtUtc).AddMinutes(laterMinutes[i]),
                            }
                            : s)
                    .ToArray();

                Assert.Equal(RecentActivity.Derive(songs, 100), RecentActivity.Derive(housekept, 100));
            });
    }
}
