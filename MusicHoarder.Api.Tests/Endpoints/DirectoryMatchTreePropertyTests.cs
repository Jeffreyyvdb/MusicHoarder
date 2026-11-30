using CsCheck;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Endpoints;

public class DirectoryMatchTreePropertyTests
{
    private static readonly Gen<string> Segment = Gen.String[Gen.Char['a', 'z'], 1, 8];

    private static readonly Gen<string> SiblingSuffix =
        Gen.Select(Gen.OneOf(Gen.Const('-'), Gen.Const('_'), Gen.Char['a', 'z']), Gen.String[Gen.Char['a', 'z'], 0, 6], (first, rest) => first + rest);

    [Fact]
    [Trait("Regression", "#801")]
    public void A_folder_beside_the_root_that_shares_its_name_as_a_prefix_keeps_its_full_path()
    {
        Gen.Select(Segment.Array[1, 3], SiblingSuffix, Segment.Array[0, 3])
            .Sample((rootSegments, suffix, below) =>
            {
                var root = "/" + string.Join('/', rootSegments);
                var directory = root + suffix + string.Concat(below.Select(s => "/" + s));
                var tree = DashboardEndpoints.BuildMatchTree(
                    [new DashboardEndpoints.MatchTreeRow(directory + "/song.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Pending)],
                    root);

                Assert.Equal(directory.TrimStart('/'), DeepestPath(tree));
            });
    }

    [Fact]
    [Trait("Regression", "#801")]
    public void A_folder_inside_the_root_is_shown_relative_to_it()
    {
        Gen.Select(Segment.Array[1, 3], Segment.Array[0, 3])
            .Sample((rootSegments, below) =>
            {
                var root = "/" + string.Join('/', rootSegments);
                var tree = DashboardEndpoints.BuildMatchTree(
                    [new DashboardEndpoints.MatchTreeRow(root + string.Concat(below.Select(s => "/" + s)) + "/song.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Pending)],
                    root);

                Assert.Equal(string.Join('/', below), DeepestPath(tree));
            });
    }

    private static string DeepestPath(DashboardEndpoints.DirectoryMatchNode node)
    {
        while (node.Children.Count > 0)
            node = node.Children.Single();
        return node.Path;
    }
}
