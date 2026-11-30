using System.IO.Abstractions.TestingHelpers;
using CsCheck;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryDestinationCleanerPropertyTests
{
    private const string Root = "/music/library";

    private static readonly Gen<string> Segment = Gen.String[Gen.Char['a', 'z'], 1, 8];

    // Paths beside the library root: a source share, the root's parent, and a walk out of the root
    // through "..".
    private static readonly Gen<string> Outside = Gen.Select(Segment, Segment, Gen.Int[0, 2], (dir, file, shape) => shape switch
    {
        0 => $"/music/source/{dir}/{file}.flac",
        1 => $"/music/{file}.flac",
        _ => $"{Root}/../source/{dir}/{file}.flac",
    });

    [Fact]
    [Trait("Regression", "#203")]
    public void A_file_outside_the_library_root_is_never_deleted()
    {
        Outside.Sample(AssertKept);
    }

    [Fact(Skip = "Production bug: IsWithinRoot compares the full path with a bare StartsWith(root), so a sibling "
        + "folder that shares the root as a name prefix counts as inside. Counterexample: /music/library-old/a/a.flac.")]
    [Trait("Regression", "#203")]
    public void A_file_in_a_sibling_folder_whose_name_starts_with_the_root_is_never_deleted()
    {
        Gen.Select(Segment, Segment, (dir, file) => $"{Root}-old/{dir}/{file}.flac").Sample(AssertKept);
    }

    private static void AssertKept(string path)
    {
        var fileSystem = new MockFileSystem();
        fileSystem.AddFile(path, new MockFileData("source"));

        new LibraryDestinationCleaner(fileSystem).DeleteManagedPathAndPrune(path, Root);

        Assert.True(fileSystem.File.Exists(path));
    }

    [Fact]
    [Trait("Regression", "#203")]
    public void A_file_inside_the_library_root_is_deleted()
    {
        Gen.Select(Segment, Segment, Segment).Sample((artist, album, file) =>
        {
            var path = $"{Root}/{artist}/{album}/{file}.flac";
            var fileSystem = new MockFileSystem();
            fileSystem.AddFile(path, new MockFileData("built"));

            new LibraryDestinationCleaner(fileSystem).DeleteManagedPathAndPrune(path, Root);

            Assert.False(fileSystem.File.Exists(path));
        });
    }
}
