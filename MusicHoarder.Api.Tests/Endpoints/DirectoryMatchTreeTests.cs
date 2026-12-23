using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

public class DirectoryMatchTreeTests
{
    private static DashboardEndpoints.MatchTreeRow Row(
        string path,
        EnrichmentStatus enrichment,
        LibraryBuildStatus build = LibraryBuildStatus.Pending,
        long sizeBytes = 0)
        => new(path, enrichment, build, sizeBytes);

    [Fact]
    public void BuildMatchTree_RollsUpCountsThroughEveryAncestor()
    {
        var rows = new[]
        {
            Row("/music/Kanye West/Donda/01.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done),
            Row("/music/Kanye West/Donda/02.mp3", EnrichmentStatus.NeedsReview),
            Row("/music/Kanye West/Yandhi/leak.mp3", EnrichmentStatus.NeedsReview),
            Row("/music/Drake/album/hit.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done),
        };

        var root = DashboardEndpoints.BuildMatchTree(rows, "/music");

        // Root rolls up everything.
        Assert.Equal(4, root.Total);
        Assert.Equal(2, root.Matched);
        Assert.Equal(2, root.NeedsReview);
        Assert.Equal(2, root.Done);

        var kanye = root.Children.Single(c => c.Name == "Kanye West");
        Assert.Equal(3, kanye.Total);
        Assert.Equal(1, kanye.Matched);
        Assert.Equal(2, kanye.NeedsReview);

        var donda = kanye.Children.Single(c => c.Name == "Donda");
        Assert.Equal(2, donda.Total);
        Assert.Equal(1, donda.Matched);
        Assert.Equal(1, donda.NeedsReview);
        Assert.Equal("Kanye West/Donda", donda.Path);
    }

    [Fact]
    public void BuildMatchTree_CountsPendingAndFailedDistinctly()
    {
        var rows = new[]
        {
            Row("/music/A/1.mp3", EnrichmentStatus.Pending),
            Row("/music/A/2.mp3", EnrichmentStatus.Failed),
        };

        var node = DashboardEndpoints.BuildMatchTree(rows, "/music").Children.Single(c => c.Name == "A");

        Assert.Equal(2, node.Total);
        Assert.Equal(0, node.Matched);
        Assert.Equal(1, node.Pending);
        Assert.Equal(1, node.Failed);
    }

    [Fact]
    public void BuildMatchTree_HandlesTrailingSlashAndBackslashesInSourceRoot()
    {
        var rows = new[]
        {
            Row("/music/A/song.mp3", EnrichmentStatus.Matched),
        };

        // Trailing slash on the configured root must not leak an empty leading segment.
        var root = DashboardEndpoints.BuildMatchTree(rows, "/music/");

        var a = Assert.Single(root.Children);
        Assert.Equal("A", a.Name);
        Assert.Equal("A", a.Path);
    }

    [Fact]
    public void BuildMatchTree_FilesDirectlyInRootDoNotCreateChildNodes()
    {
        var rows = new[]
        {
            Row("/music/loose.mp3", EnrichmentStatus.NeedsReview),
        };

        var root = DashboardEndpoints.BuildMatchTree(rows, "/music");

        Assert.Equal(1, root.Total);
        Assert.Equal(1, root.NeedsReview);
        Assert.Empty(root.Children);
    }

    [Fact]
    public void BuildMatchTree_CountsDirectFilesOnlyAtTheFoldersOwningThem()
    {
        var rows = new[]
        {
            Row("/music/a/b/x.flac", EnrichmentStatus.Matched, sizeBytes: 100),
            Row("/music/a/b/c/y.flac", EnrichmentStatus.Matched, sizeBytes: 200),
            Row("/music/a/loose.mp3", EnrichmentStatus.Pending, sizeBytes: 50),
        };

        var root = DashboardEndpoints.BuildMatchTree(rows, "/music");
        var a = root.Children.Single(c => c.Name == "a");
        var b = a.Children.Single(c => c.Name == "b");
        var c = b.Children.Single(ch => ch.Name == "c");

        // Direct files attach to the owning folder only, never to ancestors.
        Assert.Equal(1, a.DirectFiles);   // loose.mp3
        Assert.Equal(1, b.DirectFiles);   // x.flac
        Assert.Equal(1, c.DirectFiles);   // y.flac
        Assert.Equal(0, root.DirectFiles);

        // Size rolls up cumulatively through every ancestor.
        Assert.Equal(350, a.SizeBytes);
        Assert.Equal(300, b.SizeBytes);
        Assert.Equal(200, c.SizeBytes);
        Assert.Equal(350, root.SizeBytes);
    }

    [Fact]
    public void BuildMatchTree_FlagsExpectedLowNodesByPath()
    {
        var rows = new[]
        {
            Row("/music/Kanye West/Donda/01.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done),
            Row("/music/Kanye West/Yandhi/leak.mp3", EnrichmentStatus.Failed),
            Row("/music/Drake/album/hit.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done),
        };

        var expectedLow = new HashSet<string>(StringComparer.Ordinal) { "Kanye West/Yandhi" };
        var root = DashboardEndpoints.BuildMatchTree(rows, "/music", expectedLow);

        var kanye = root.Children.Single(c => c.Name == "Kanye West");
        var yandhi = kanye.Children.Single(c => c.Name == "Yandhi");
        var donda = kanye.Children.Single(c => c.Name == "Donda");

        Assert.True(yandhi.ExpectedLow);   // tagged
        Assert.False(donda.ExpectedLow);   // a sibling, not tagged
        Assert.False(kanye.ExpectedLow);   // the parent path was not tagged
        Assert.False(root.ExpectedLow);
    }

    [Fact]
    public void BuildMatchTree_WithoutPreferences_LeavesEveryNodeNotExpectedLow()
    {
        var rows = new[] { Row("/music/A/song.mp3", EnrichmentStatus.Matched) };

        var root = DashboardEndpoints.BuildMatchTree(rows, "/music");

        Assert.False(root.ExpectedLow);
        Assert.False(root.Children.Single().ExpectedLow);
    }

    [Theory]
    [InlineData(EnrichmentStatus.Matched, LibraryBuildStatus.Done, "written")]
    [InlineData(EnrichmentStatus.Matched, LibraryBuildStatus.Pending, "matched")]
    [InlineData(EnrichmentStatus.NeedsReview, LibraryBuildStatus.Pending, "review")]
    [InlineData(EnrichmentStatus.Failed, LibraryBuildStatus.Pending, "failed")]
    [InlineData(EnrichmentStatus.Pending, LibraryBuildStatus.Pending, "queued")]
    public void DeriveFileState_MapsStatusPairsToTheUiState(
        EnrichmentStatus enrichment, LibraryBuildStatus build, string expected)
    {
        Assert.Equal(expected, DashboardEndpoints.DeriveFileState(enrichment, build));
    }

    [Theory]
    [InlineData("a/b/x.flac", "a/b", true)]
    [InlineData("a/b/c/y.flac", "a/b", false)]
    [InlineData("a/b", "a/b", false)]
    [InlineData("loose.mp3", "", true)]
    [InlineData("a/loose.mp3", "", false)]
    public void IsDirectChild_OnlyMatchesFilesImmediatelyInsideTheFolder(
        string sourcePath, string prefix, bool expected)
    {
        Assert.Equal(expected, DashboardEndpoints.IsDirectChild(sourcePath, prefix));
    }

    [Fact]
    public void BuildMatchTree_DoesNotRelativizeASiblingDirectoryThatSharesTheRootAsAPrefix()
    {
        var rows = new[]
        {
            Row("/root/music/Kanye West/Donda/01.mp3", EnrichmentStatus.Matched),
            Row("/root/music-demo/Frank Ocean/channel ORANGE/Bad Religion.flac", EnrichmentStatus.NeedsReview),
        };

        var root = DashboardEndpoints.BuildMatchTree(rows, "/root/music");

        Assert.Equal("Kanye West", root.Children.Single(c => c.Name == "Kanye West").Path);
        Assert.DoesNotContain(root.Children, c => c.Name == "-demo");
    }

    [Fact]
    public void SourceRootFor_starts_the_demo_account_at_its_own_media_folder()
    {
        var options = new MusicEnricherOptions { SourceDirectory = "/root/music", DemoMediaDirectory = "/root/music-demo" };

        var demoRoot = DashboardEndpoints.SourceRootFor(TestCurrentUserAccessor.DemoUser, options);
        var tree = DashboardEndpoints.BuildMatchTree(
            [Row("/root/music-demo/Frank Ocean/channel ORANGE/Bad Religion.flac", EnrichmentStatus.Matched)], demoRoot);

        Assert.Equal("Frank Ocean", tree.Children.Single().Path);
        Assert.Equal(
            "/root/music-demo/Frank Ocean",
            EnrichmentEndpoints.ResolveFolderPrefix(demoRoot, tree.Children.Single().Path));
        Assert.Equal("/root/music", DashboardEndpoints.SourceRootFor(TestCurrentUserAccessor.OwnerUser, options));
        Assert.Equal("/root/music", DashboardEndpoints.SourceRootFor(TestCurrentUserAccessor.FriendUser, options));
        Assert.Equal(
            "/root/music",
            DashboardEndpoints.SourceRootFor(TestCurrentUserAccessor.DemoUser, new MusicEnricherOptions { SourceDirectory = "/root/music" }));
    }

    [Fact]
    public async Task GetDirectoryFiles_ReturnsOnlyDirectChildren_AcrossRootNestedAndSpecialCharacterPaths()
    {
        var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var owner = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);

        await using (var seed = new MusicHoarderDbContext(dbOptions))
        {
            seed.Songs.AddRange(
                MakeSong("/music/root_b.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done, 0.98, "/dest/root_b.mp3"),
                MakeSong("/music/root_a.flac", EnrichmentStatus.NeedsReview, LibraryBuildStatus.Pending),
                MakeSong("/music/Kanye/02_beta.mp3", EnrichmentStatus.Failed, LibraryBuildStatus.Pending),
                MakeSong("/music/Kanye/01_Alpha.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Pending, 0.91),
                MakeSong("/music/Kanye/Donda/nested.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done),
                MakeSong("/music/Kanye West/sibling.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Done),
                MakeSong("/music/100%_hits/direct.flac", EnrichmentStatus.Pending, LibraryBuildStatus.Pending),
                MakeSong("/music/100%_hits/sub/nested.flac", EnrichmentStatus.Pending, LibraryBuildStatus.Pending),
                MakeSong("/music/100X_hits/wildcard_collision.flac", EnrichmentStatus.Pending, LibraryBuildStatus.Pending),
                MakeSong("bare_file.mp3", EnrichmentStatus.Matched, LibraryBuildStatus.Pending),
                new SongMetadata
                {
                    OwnerUserId = TestCurrentUserAccessor.OwnerUser.Id,
                    SourcePath = "/music/Kanye/deleted.mp3",
                    FileName = "deleted.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 100,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    DeletedAtUtc = DateTime.UtcNow,
                });
            await seed.SaveChangesAsync();
        }

        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/music" });

        await using var db = new MusicHoarderDbContext(dbOptions, owner);

        // Subfolder without trailing slash: excludes nested "Donda/nested.mp3", sibling "Kanye West/sibling.mp3", and deleted rows.
        var kanyePayload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("Kanye", db, opts, owner));
        Assert.Equal("Kanye", kanyePayload["Path"]?.GetValue<string>());
        Assert.Equal(2, kanyePayload["Count"]?.GetValue<int>());
        var kanyeFiles = kanyePayload["Files"]!.AsArray();
        Assert.Equal(["01_Alpha.flac", "02_beta.mp3"], kanyeFiles.Select(f => f!["FileName"]!.GetValue<string>()).ToList());
        Assert.Equal("matched", kanyeFiles[0]!["State"]?.GetValue<string>());
        Assert.Equal("failed", kanyeFiles[1]!["State"]?.GetValue<string>());
        Assert.Equal(0.91, kanyeFiles[0]!["MatchConfidence"]?.GetValue<double>());

        // Trailing slash on path produces identical direct-child matches.
        var kanyeSlashPayload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("Kanye/", db, opts, owner));
        Assert.Equal(2, kanyeSlashPayload["Count"]?.GetValue<int>());

        // Root folder (path = null and path = "") returns only direct files under /music.
        var rootNullPayload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles(null, db, opts, owner));
        Assert.Equal(string.Empty, rootNullPayload["Path"]?.GetValue<string>());
        Assert.Equal(2, rootNullPayload["Count"]?.GetValue<int>());
        Assert.Equal(
            ["root_a.flac", "root_b.mp3"],
            rootNullPayload["Files"]!.AsArray().Select(f => f!["FileName"]!.GetValue<string>()).ToList());
        Assert.Equal("written", rootNullPayload["Files"]![1]!["State"]?.GetValue<string>());
        Assert.Equal("/dest/root_b.mp3", rootNullPayload["Files"]![1]!["DestinationPath"]?.GetValue<string>());

        // Special characters (% and _) must not act as wildcards.
        var specialPayload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("100%_hits", db, opts, owner));
        Assert.Equal(1, specialPayload["Count"]?.GetValue<int>());
        Assert.Equal("direct.flac", specialPayload["Files"]![0]!["FileName"]?.GetValue<string>());

        // Empty-prefix root query returns only bare filenames with no slash.
        var emptyOpts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "" });
        var bareRootPayload = ToJsonObject(await DashboardEndpoints.GetDirectoryFiles("", db, emptyOpts, owner));
        Assert.Equal(1, bareRootPayload["Count"]?.GetValue<int>());
        Assert.Equal("bare_file.mp3", bareRootPayload["Files"]![0]!["FileName"]?.GetValue<string>());
    }

    private static SongMetadata MakeSong(
        string sourcePath,
        EnrichmentStatus enrichment,
        LibraryBuildStatus build,
        double? matchConfidence = null,
        string? destinationPath = null) => new()
        {
            OwnerUserId = TestCurrentUserAccessor.OwnerUser.Id,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = Path.GetExtension(sourcePath),
            FileSizeBytes = 2048,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = enrichment,
            LibraryBuildStatus = build,
            MatchConfidence = matchConfidence,
            DestinationPath = destinationPath,
        };

    private static JsonObject ToJsonObject(IResult result)
    {
        var value = Assert.IsAssignableFrom<IValueHttpResult>(result).Value;
        return JsonSerializer.SerializeToNode(value)!.AsObject();
    }
}
