using CsCheck;
using MusicHoarder.Api.Snapshots;

namespace MusicHoarder.Api.Tests.Snapshots;

public class EnrichmentSnapshotServicePropertyTests
{
    private static readonly Gen<string> Core =
        Gen.Select(Gen.Int[0, 40], Gen.Int[0, 40], Gen.Int[0, 40], (major, minor, patch) => $"{major}.{minor}.{patch}");

    private static readonly Gen<string> BuildMetadata =
        Gen.String[Gen.OneOf(Gen.Char['a', 'z'], Gen.Char['0', '9'], Gen.Const('.')), 1, 40];

    private static readonly Gen<string> Padding = Gen.String[Gen.Char[' ', ' '], 0, 3];

    [Fact]
    [Trait("Regression", "#144")]
    public void A_resolved_version_is_the_bare_semver_without_build_metadata()
    {
        Gen.Select(Padding, Core, BuildMetadata, Padding)
            .Sample((lead, core, build, trail) =>
                Assert.Equal(core, EnrichmentSnapshotService.ResolveVersion($"{lead}{core}+{build}{trail}")));
    }
}
