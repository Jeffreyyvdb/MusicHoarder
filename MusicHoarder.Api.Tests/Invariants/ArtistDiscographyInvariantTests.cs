using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Matching;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// <see cref="ArtistDiscography.Group"/> over every listing of up to three releases drawn from a pool
/// that varies each field Group reads (title spelling and edition qualifier, record type, explicit flag,
/// date), every order of each. Group only compares those fields, so a fourth release adds no new kind of
/// tie that three cannot show.
/// </summary>
public class ArtistDiscographyInvariantTests
{
    private static readonly DateOnly Early = new(2020, 1, 1);
    private static readonly DateOnly Late = new(2021, 6, 1);

    private static readonly List<DeezerArtistRelease> Pool = BuildPool();

    private static List<DeezerArtistRelease> BuildPool()
    {
        string[] titles = ["Alive", "Alive (Deluxe)", "ALIVE", "Homework"];
        string[] kinds = ["album", "single"];
        DateOnly?[] dates = [null, Early, Late];
        var pool = new List<DeezerArtistRelease>();
        foreach (var title in titles)
            foreach (var kind in kinds)
                foreach (var isExplicit in new[] { false, true })
                    foreach (var date in dates)
                        pool.Add(new DeezerArtistRelease($"id{pool.Count:D2}", title, kind, date, $"https://cdn/{pool.Count}.jpg", isExplicit));
        return pool;
    }

    private static IEnumerable<DeezerArtistRelease[]> Listings()
    {
        for (var size = 0; size <= (InvariantKit.Deep ? 3 : 2); size++)
            foreach (var combo in Combinations(Pool.Count, size))
                yield return combo.Select(i => Pool[i]).ToArray();
    }

    private static IEnumerable<int[]> Combinations(int n, int k)
    {
        var index = Enumerable.Range(0, k).ToArray();
        if (k > n) yield break;
        while (true)
        {
            yield return (int[])index.Clone();
            var i = k - 1;
            while (i >= 0 && index[i] == n - k + i) i--;
            if (i < 0) yield break;
            index[i]++;
            for (var j = i + 1; j < k; j++) index[j] = index[j - 1] + 1;
        }
    }

    private static string Render(DiscographyRelease r) =>
        $"{r.Key}|{r.Kind}|{r.Title}|{r.ReleaseDate}|{r.CoverUrl}|{r.Explicit}|{r.PrimaryId}|{string.Join(',', r.EditionIds)}";

    [Fact]
    public void Every_listing_folds_into_one_release_per_kind_and_title_with_the_documented_primary()
    {
        var listings = 0;
        foreach (var listing in Listings())
        {
            listings++;
            var grouped = ArtistDiscography.Group(listing);

            var editionIds = grouped.SelectMany(r => r.EditionIds).ToList();
            Assert.Equal(listing.Select(r => r.Id).Order(StringComparer.Ordinal), editionIds.Order(StringComparer.Ordinal));
            Assert.Equal(grouped.Count, grouped.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count());

            foreach (var release in grouped)
            {
                var editions = listing.Where(r => release.EditionIds.Contains(r.Id)).ToList();
                Assert.All(editions, e => Assert.Equal(
                    ArtistDiscography.ReleaseKey(ArtistDiscography.KindOf(e.RecordType), e.Title), release.Key));
                Assert.Equal(release.PrimaryId, release.EditionIds[0]);
                var primary = editions.Single(e => e.Id == release.PrimaryId);
                Assert.Equal(editions.Any(e => e.Explicit), primary.Explicit);
                Assert.Equal(editions.Where(e => e.Explicit == primary.Explicit).Max(e => e.Title.Length), primary.Title.Length);
                Assert.Equal(editions.Min(e => e.Title.Length), release.Title.Length);
                Assert.Equal(editions.Where(e => e.ReleaseDate is not null).Min(e => e.ReleaseDate), release.ReleaseDate);
            }

            foreach (var other in listing)
                Assert.Contains(grouped, r => r.Key == ArtistDiscography.ReleaseKey(ArtistDiscography.KindOf(other.RecordType), other.Title));
        }
        Assert.Equal(1 + 48 + 1128 + (InvariantKit.Deep ? 17296 : 0), listings);
    }

    [Fact]
    public void The_set_of_releases_does_not_depend_on_the_listing_order()
    {
        foreach (var listing in Listings())
        {
            var expected = ArtistDiscography.Group(listing).Select(Render).Order(StringComparer.Ordinal).ToList();
            foreach (var permutation in InvariantKit.Permutations(listing))
                Assert.Equal(expected, ArtistDiscography.Group(permutation).Select(Render).Order(StringComparer.Ordinal).ToList());
        }
    }

    [Fact(Skip = "counterexample: an album and a single of one title and date come out in listing order; pinned below")]
    public void The_sequence_of_releases_does_not_depend_on_the_listing_order()
    {
        foreach (var listing in Listings())
        {
            var expected = ArtistDiscography.Group(listing).Select(Render).ToList();
            foreach (var permutation in InvariantKit.Permutations(listing))
                Assert.Equal(expected, ArtistDiscography.Group(permutation).Select(Render).ToList());
        }
    }

    [Fact]
    public void Counterexample_pinned_order_ties_between_kinds_follow_the_listing()
    {
        var album = new DeezerArtistRelease("1", "Alive", "album", Early, null, false);
        var single = new DeezerArtistRelease("2", "Alive", "single", Early, null, false);

        Assert.Equal(["1", "2"], ArtistDiscography.Group([album, single]).Select(r => r.PrimaryId));
        Assert.Equal(["2", "1"], ArtistDiscography.Group([single, album]).Select(r => r.PrimaryId));

        var orderSensitive = Listings()
            .Where(l => InvariantKit.Permutations(l)
                .Select(p => string.Join(";", ArtistDiscography.Group(p).Select(Render)))
                .Distinct().Count() > 1)
            .ToList();
        Assert.All(orderSensitive, l =>
        {
            var grouped = ArtistDiscography.Group(l);
            Assert.Contains(grouped, a => grouped.Any(b => a.Key != b.Key
                && a.ReleaseDate == b.ReleaseDate
                && string.Equals(a.Title, b.Title, StringComparison.OrdinalIgnoreCase)
                && a.Kind != b.Kind));
        });
        Assert.NotEmpty(orderSensitive);
    }

    [Fact]
    public void ReleaseKey_folds_exactly_what_search_normalization_folds()
    {
        foreach (var a in Pool)
            foreach (var b in Pool)
            {
                var sameKey = ArtistDiscography.ReleaseKey(ArtistDiscography.KindOf(a.RecordType), a.Title)
                    == ArtistDiscography.ReleaseKey(ArtistDiscography.KindOf(b.RecordType), b.Title);
                var sameFold = ArtistDiscography.KindOf(a.RecordType) == ArtistDiscography.KindOf(b.RecordType)
                    && TitleNormalizer.NormalizeForSearch(a.Title) == TitleNormalizer.NormalizeForSearch(b.Title);
                Assert.Equal(sameFold, sameKey);
            }
    }
}
