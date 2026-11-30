using CsCheck;
using MusicHoarder.Api.Version;

namespace MusicHoarder.Api.Tests.Version;

public class SemVerComparerPropertyTests
{
    private static readonly Gen<(int Major, int Minor, int Patch)> Number =
        Gen.Select(Gen.Int[0, 5], Gen.Int[0, 12], Gen.Int[0, 12]);

    private static readonly Gen<string> Sha =
        Gen.String[Gen.OneOf(Gen.Char['0', '9'], Gen.Char['a', 'f']), 7, 12];

    private static readonly Gen<bool?> CommitHasLatest = Gen.OneOf<bool?>(null, true, false);

    private static string Text((int Major, int Minor, int Patch) v) => $"{v.Major}.{v.Minor}.{v.Patch}";

    private static ReleaseUpdateSnapshot Snapshot(string latest, bool? commitHasLatest) =>
        new(latest, "https://example.invalid/release", null, DateTime.UtcNow, "v" + latest, commitHasLatest);

    [Fact]
    [Trait("Regression", "#772")]
    public void An_edge_build_offers_an_update_only_once_its_commit_is_known_to_lack_the_release()
    {
        Gen.Select(Number, Number, Sha, CommitHasLatest)
            .Where((running, latest, _, _) => latest.CompareTo(running) > 0)
            .Sample((running, latest, sha, commitHasLatest) =>
                Assert.Equal(
                    commitHasLatest == false,
                    SemVerComparer.IsUpdateAvailable($"{Text(running)}-edge.g{sha}", Snapshot(Text(latest), commitHasLatest))));
    }

    [Fact]
    [Trait("Regression", "#772")]
    public void A_release_build_offers_an_update_exactly_when_the_release_is_newer()
    {
        Gen.Select(Number, Number, CommitHasLatest)
            .Sample((running, latest, commitHasLatest) =>
                Assert.Equal(
                    latest.CompareTo(running) > 0,
                    SemVerComparer.IsUpdateAvailable(Text(running), Snapshot(Text(latest), commitHasLatest))));
    }

    [Fact]
    [Trait("Regression", "#772")]
    public void An_edge_builds_commit_is_read_back_from_its_version()
    {
        Gen.Select(Number, Sha)
            .Sample((running, sha) => Assert.Equal(sha, SemVerComparer.EdgeCommit($"{Text(running)}-edge.g{sha}")));
    }
}
