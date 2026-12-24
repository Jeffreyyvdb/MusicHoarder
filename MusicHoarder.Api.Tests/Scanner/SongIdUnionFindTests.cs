using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Scanner;

public class SongIdUnionFindTests
{
    [Fact]
    public void Union_IsTransitive_AndTheRootIsAlwaysTheLowestIdOfTheSet()
    {
        var uf = new SongIdUnionFind();
        uf.Union(20, 30);
        uf.Union(30, 40);
        uf.Union(5, 40);   // a lower id joining late still becomes the root

        Assert.All(new[] { 5, 20, 30, 40 }, id => Assert.Equal(5, uf.Find(id)));
    }

    [Fact]
    public void Clusters_GroupEveryRegisteredId_SingletonsIncluded()
    {
        var uf = new SongIdUnionFind();
        uf.Union(1, 2);
        uf.Union(7, 8);
        uf.Find(5);

        var clusters = uf.Clusters().Select(c => c.Order().ToList()).OrderBy(c => c[0]).ToList();

        Assert.Equal(3, clusters.Count);
        Assert.Equal([1, 2], clusters[0]);
        Assert.Equal([5], clusters[1]);
        Assert.Equal([7, 8], clusters[2]);
    }

    [Fact]
    public void Clusters_MergeTwoExistingSets_WhenALaterLinkBridgesThem()
    {
        var uf = new SongIdUnionFind();
        uf.Union(1, 2);
        uf.Union(7, 8);
        uf.Union(2, 7);

        var cluster = Assert.Single(uf.Clusters());
        Assert.Equal([1, 2, 7, 8], cluster.Order());
        Assert.Equal(1, uf.Find(8));
    }
}
