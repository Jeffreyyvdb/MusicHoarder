namespace MusicHoarder.Api.Tests;

/// <summary>Finds files of the repository from the test binaries.</summary>
internal static class RepoFiles
{
    public static string Root { get; } = FindRoot();

    public static string PathTo(string relative) => Path.Combine(Root, relative);

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "MusicHoarder.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("The repository root was not found above the test binaries.");
    }
}
