using System.IO.Abstractions.TestingHelpers;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryDestinationCleanerTests
{
    [Fact]
    public void DeleteManagedPathAndPrune_PathWithinRoot_DeletesAndPrunes()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/dest/Artist/Album/01 - Track.flac"] = new MockFileData("audio"),
        });

        new LibraryDestinationCleaner(fileSystem).DeleteManagedPathAndPrune(
            "/dest/Artist/Album/01 - Track.flac", "/dest");

        Assert.False(fileSystem.File.Exists("/dest/Artist/Album/01 - Track.flac"));
        // Now-empty managed folders are pruned up to (but not including) the root.
        Assert.False(fileSystem.Directory.Exists("/dest/Artist/Album"));
        Assert.False(fileSystem.Directory.Exists("/dest/Artist"));
        Assert.True(fileSystem.Directory.Exists("/dest"));
    }

    [Theory]
    [InlineData("/dest")]
    [InlineData("/dest/")]
    public void DeleteManagedPathAndPrune_NeverPrunesTheRootItself(string root)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/dest/track.flac"] = new MockFileData("audio"),
        });

        new LibraryDestinationCleaner(fileSystem).DeleteManagedPathAndPrune("/dest/track.flac", root);

        Assert.False(fileSystem.File.Exists("/dest/track.flac"));
        Assert.True(fileSystem.Directory.Exists("/dest"));
    }
}
