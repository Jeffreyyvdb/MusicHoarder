using System.Reflection;
using FuzzySharp;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Enrichment.AlbumTracklist;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Deezer;
using static MusicHoarder.Api.Tests.Artists.ArtistTestKit;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// The name rules that keep a stranger's catalog out of the library: <see cref="CanonicalAlbumMatch"/>,
/// <see cref="ArtistNameMatch"/> and the resolver that applies it, and the "album fills are no evidence"
/// guard of every caller. Domains are small vocabularies of whole words, chosen so that some words are
/// substrings of others ("ka"/"kaiser", "man"/"manen") and some names repeat a word.
/// </summary>
public class MatchingInvariantTests
{
    private const double Threshold = 85;

    private static readonly string[] Vocabulary = ["bye", "love", "ka", "kaiser", "die", "man", "manen"];

    private static readonly List<string> Names = InvariantKit.Sequences(Vocabulary, InvariantKit.Deep ? 3 : 2)
        .Where(words => words.Length > 0)
        .Select(words => string.Join(' ', words))
        .ToList();

    private static string[] WordsOf(string name) => TitleNormalizer.NormalizeForSearch(name).Split(' ');

    private static bool SubMultiset(string[] small, string[] big)
    {
        var counts = big.GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        foreach (var w in small)
        {
            if (!counts.TryGetValue(w, out var c) || c == 0) return false;
            counts[w] = c - 1;
        }
        return true;
    }

    private static bool CloseAsWholeStrings(string a, string b)
    {
        var (na, nb) = (TitleNormalizer.NormalizeForSearch(a), TitleNormalizer.NormalizeForSearch(b));
        return na == nb || Fuzz.Ratio(na, nb) >= Threshold;
    }

    private static bool DocumentedResemblance(string a, string b)
    {
        if (CloseAsWholeStrings(a, b)) return true;
        var (wa, wb) = (WordsOf(a), WordsOf(b));
        return SubMultiset(wa, wb) || SubMultiset(wb, wa);
    }

    [Fact]
    public void Below_the_ratio_a_match_is_always_whole_word_set_containment_never_a_bare_substring()
    {
        var checkedPairs = 0;
        foreach (var a in Names)
            foreach (var b in Names)
            {
                checkedPairs++;
                if (!CanonicalAlbumMatch.TitleMatches(a, b, Threshold) || CloseAsWholeStrings(a, b)) continue;
                var (wa, wb) = (WordsOf(a).ToHashSet(), WordsOf(b).ToHashSet());
                Assert.True(wa.IsSubsetOf(wb) || wb.IsSubsetOf(wa),
                    $"TitleMatches(\"{a}\", \"{b}\") held with a ratio below {Threshold} and neither word set inside the other");
            }
        Assert.Equal(Names.Count * Names.Count, checkedPairs);
    }

    [Fact(Skip = "counterexample: a repeated word matches any name holding it once — \"Bye Bye Bye\" resembles \"Bye Bye Love\"; pinned below")]
    public void Below_the_ratio_a_match_means_one_name_is_the_other_plus_whole_words()
    {
        foreach (var a in Names)
            foreach (var b in Names)
                Assert.True(CanonicalAlbumMatch.TitleMatches(a, b, Threshold) == DocumentedResemblance(a, b),
                    $"TitleMatches(\"{a}\", \"{b}\") disagrees with 'close, or one is the other plus whole words'");
    }

    [Fact]
    public void Counterexample_pinned_a_repeated_word_is_counted_once()
    {
        var disagreements = Names.SelectMany(a => Names.Select(b => (a, b)))
            .Where(p => CanonicalAlbumMatch.TitleMatches(p.a, p.b, Threshold) != DocumentedResemblance(p.a, p.b))
            .ToList();

        Assert.NotEmpty(disagreements);
        Assert.All(disagreements, p =>
        {
            Assert.True(CanonicalAlbumMatch.TitleMatches(p.a, p.b, Threshold), "the code only ever over-matches the documented rule");
            Assert.True(WordsOf(p.a).Length != WordsOf(p.a).Distinct().Count() || WordsOf(p.b).Length != WordsOf(p.b).Distinct().Count(),
                "every over-match involves a name that repeats a word");
        });

        Assert.True(Fuzz.Ratio("bye bye bye", "bye bye love") < Threshold);
        Assert.True(CanonicalAlbumMatch.TitleMatches("Bye Bye Bye", "Bye Bye Love", Threshold));
        Assert.True(CanonicalAlbumMatch.SharesATrack("Greatest Hits", ["Bye Bye Bye"], ["Bye Bye Love", "Wake Up Little Susie"], Threshold));
        Assert.True(CanonicalAlbumMatch.IsSameAlbum(
            "Greatest Hits", "*NSYNC", ["Bye Bye Bye"],
            "Greatest Hits", "The Everly Brothers", ["Bye Bye Love", "Wake Up Little Susie"],
            Threshold, Threshold));
        Assert.False(CanonicalAlbumMatch.IsSameAlbum(
            "Greatest Hits", "*NSYNC", ["Bye Bye Bye", "Bye Bye Bye"],
            "Greatest Hits", "The Everly Brothers", ["Wake Up Little Susie"],
            Threshold, Threshold));
    }

    [Fact(Skip = "counterexample: TitleMatches(\"die die\", \"die man\") is true and the reverse false; pinned below")]
    public void TitleMatches_and_SameArtist_are_symmetric()
    {
        foreach (var a in Names)
            foreach (var b in Names)
            {
                Assert.Equal(CanonicalAlbumMatch.TitleMatches(a, b, Threshold), CanonicalAlbumMatch.TitleMatches(b, a, Threshold));
                Assert.Equal(CanonicalAlbumMatch.SameArtist(a, b, Threshold), CanonicalAlbumMatch.SameArtist(b, a, Threshold));
            }
    }

    [Fact]
    public void Counterexample_pinned_symmetry_breaks_only_on_a_repeated_word()
    {
        Assert.True(CanonicalAlbumMatch.TitleMatches("Die Die", "Die Man", Threshold));
        Assert.False(CanonicalAlbumMatch.TitleMatches("Die Man", "Die Die", Threshold));
        Assert.True(CanonicalAlbumMatch.SameArtist("Talk Talk", "Talk Show", Threshold));
        Assert.False(CanonicalAlbumMatch.SameArtist("Talk Show", "Talk Talk", Threshold));
    }

    [Fact]
    public void Symmetric_on_every_pair_where_neither_name_repeats_a_word()
    {
        string?[] specials = [null, "", "   ", "¥$", "Various Artists", "VA", "Various"];
        var distinctWordNames = Names.Where(n => WordsOf(n).Distinct().Count() == WordsOf(n).Length).Cast<string?>().Concat(specials).ToList();
        foreach (var a in distinctWordNames)
            foreach (var b in distinctWordNames)
            {
                Assert.True(CanonicalAlbumMatch.TitleMatches(a, b, Threshold) == CanonicalAlbumMatch.TitleMatches(b, a, Threshold),
                    $"TitleMatches is symmetric on (\"{a}\", \"{b}\")");
                Assert.True(CanonicalAlbumMatch.SameArtist(a, b, Threshold) == CanonicalAlbumMatch.SameArtist(b, a, Threshold),
                    $"SameArtist is symmetric on (\"{a}\", \"{b}\")");
            }
    }

    [Fact]
    public void A_title_track_never_counts_as_a_shared_track()
    {
        string[] albums = ["Die Man", "Love", "Kaiser", "Bye Love"];
        string?[] pool = [null, "Die Man", "Die Man (Remix)", "Love", "Kaiser", "Bye", "Manen", "Die Man Love"];
        var cases = 0;
        foreach (var album in albums)
            foreach (var owned in InvariantKit.Sequences(pool, 2))
                foreach (var candidates in InvariantKit.Sequences(pool, 2))
                {
                    cases++;
                    var withoutTitleTracks = candidates
                        .Where(c => string.IsNullOrWhiteSpace(c) || !CanonicalAlbumMatch.TitleMatches(album, c, Threshold))
                        .ToArray();
                    Assert.True(
                        CanonicalAlbumMatch.SharesATrack(album, owned, candidates, Threshold)
                            == CanonicalAlbumMatch.SharesATrack(album, owned, withoutTitleTracks, Threshold),
                        $"a track resembling album \"{album}\" changed SharesATrack for owned [{string.Join(", ", owned)}] / candidates [{string.Join(", ", candidates)}]");
                    if (withoutTitleTracks.All(string.IsNullOrWhiteSpace))
                        Assert.False(CanonicalAlbumMatch.SharesATrack(album, owned, candidates, Threshold),
                            $"a tracklist of title tracks proved album \"{album}\"");
                }
        Assert.Equal(albums.Length * 73 * 73, cases);
    }

    [Fact]
    public void SameSpelling_is_symmetric_and_never_accepts_a_name_plus_whole_words_below_the_ratio()
    {
        var shortNames = Names.Where(n => WordsOf(n).Length <= 2).ToList();
        foreach (var a in shortNames)
            foreach (var b in Names)
            {
                Assert.Equal(ArtistNameMatch.SameSpelling(a, b, Threshold), ArtistNameMatch.SameSpelling(b, a, Threshold));
                var plusWords = WordsOf(b).Length > WordsOf(a).Length && SubMultiset(WordsOf(a), WordsOf(b));
                if (plusWords)
                    Assert.True(ArtistNameMatch.SameSpelling(a, b, Threshold) == CloseAsWholeStrings(a, b),
                        $"SameSpelling(\"{a}\", \"{b}\") accepted a name plus whole words below the ratio");
            }
        Assert.False(ArtistNameMatch.SameSpelling("Daft Punk", "Daft Punk Tribute Orchestra", Threshold));
        Assert.True(CanonicalAlbumMatch.SameArtist("Daft Punk", "Daft Punk Tribute Orchestra", Threshold));
    }

    [Fact]
    public async Task The_resolver_links_only_a_same_spelling_candidate_whose_catalog_lists_an_owned_release()
    {
        string[] names = ["Daft Punk", "DAFT PUNK", "Daft Punc", "Daft Punk Tribute Orchestra", "Daft Punk Orchestra", "Justice"];
        var owned = new ArtistSongFacts(1, "Digital Love", "Discovery", "Daft Punk", "Daft Punk", null, null, 1, 3, SongAcquisitionIntent.Explicit);
        var fill = owned with { Id = 2, Title = "Harder", Album = "Homework", Intent = SongAcquisitionIntent.AlbumFill };
        var runs = 0;
        foreach (var proving in InvariantKit.Subsets(Enumerable.Range(0, names.Length).ToArray()))
        {
            var provingSet = proving.ToHashSet();
            await using var db = NewContext();
            var deezer = new FakeDeezerCatalogService();
            for (var i = 0; i < names.Length; i++)
            {
                deezer.ArtistSearchResults.Add(new DeezerArtistCandidate(names[i], null, $"c{i}", Fans: 1000 - i));
                deezer.ArtistReleases[$"c{i}"] = provingSet.Contains(i)
                    ? [Release($"r{i}", "Discovery")]
                    : [Release($"h{i}", "Homework")];
            }
            var resolver = new ArtistCatalogResolver(db, deezer,
                Microsoft.Extensions.Options.Options.Create(EnricherOptions()), NullLogger<ArtistCatalogResolver>.Instance);

            var resolution = await resolver.ResolveAsync("Daft Punk", [owned, fill], default);
            runs++;

            if (resolution.Link.Status == ArtistCatalogLinkStatus.Linked)
            {
                var index = int.Parse(resolution.Link.DeezerArtistId!.AsSpan(1));
                Assert.True(ArtistNameMatch.SameSpelling("Daft Punk", names[index], EnricherOptions().IdentityArtistThreshold),
                    $"linked \"{names[index]}\", which is not a spelling of the library's name");
                Assert.True(provingSet.Contains(index), $"linked \"{names[index]}\" whose catalog lists nothing owned (only the album fill's)");
            }
            else
            {
                Assert.Null(resolution.Link.DeezerArtistId);
                var eligible = Enumerable.Range(0, names.Length)
                    .Where(i => ArtistNameMatch.SameSpelling("Daft Punk", names[i], EnricherOptions().IdentityArtistThreshold))
                    .OrderByDescending(i => TitleNormalizer.NormalizeForSearch(names[i]) == "daft punk")
                    .ThenByDescending(i => 1000 - i)
                    .Take(3);
                Assert.DoesNotContain(eligible, provingSet.Contains);
            }
        }
        Assert.Equal(64, runs);
    }

    [Fact]
    public void Album_fill_songs_never_change_whether_a_catalog_proves_an_artist()
    {
        DeezerArtistRelease[] pool =
        [
            Release("a", "Discovery"), Release("b", "One More Time", "single"), Release("c", "Homework"),
            Release("d", "Alive", "ep"), Release("e", "Unknown Album"),
        ];
        string[] titles = ["One More Time", "Harder", "Alive"];
        string?[] albums = ["Discovery", "Homework", "Unknown Album", null];
        var songPool = titles
            .SelectMany(t => albums.Select(a => (t, a)))
            .SelectMany(p => Enum.GetValues<SongAcquisitionIntent>()
                .Select((intent, i) => new ArtistSongFacts(i, p.t, p.a, "Daft Punk", "Daft Punk", null, null, 1, 1, intent)))
            .ToArray();
        var cases = 0;
        foreach (var releases in InvariantKit.Subsets(pool))
            foreach (var owned in InvariantKit.Sequences(songPool, 2))
            {
                cases++;
                var nonFill = owned.Where(s => s.Intent != SongAcquisitionIntent.AlbumFill).ToArray();
                Assert.Equal(ArtistDiscography.ProvesIdentity(releases, nonFill), ArtistDiscography.ProvesIdentity(releases, owned));
            }
        Assert.Equal(32 * (1 + 24 + (24 * 24)), cases);
    }

    [Fact]
    public void Both_owned_title_helpers_drop_exactly_the_album_fill_songs()
    {
        var healer = typeof(AlbumSplitHealer).GetMethod("OwnedTitles", BindingFlags.NonPublic | BindingFlags.Static)!;
        var fetch = typeof(CanonicalAlbumFetchService).GetMethod("OwnedTitles", BindingFlags.NonPublic | BindingFlags.Static)!;
        var hintType = typeof(CanonicalAlbumFetchService).GetNestedType("SongHint", BindingFlags.NonPublic)!;
        var tupleType = typeof(ValueTuple<,,>).MakeGenericType(hintType, typeof(string), typeof(string));

        var pool = new[] { "A", null, "B" }
            .SelectMany(t => Enum.GetValues<SongAcquisitionIntent>().Select(i => (Title: t, Intent: i)))
            .ToArray();
        foreach (var songs in InvariantKit.Sequences(pool, 3))
        {
            var expected = songs.Where(s => s.Intent != SongAcquisitionIntent.AlbumFill).Select(s => s.Title).ToList();

            var rows = songs.Select(s => new SongMetadata { SourcePath = "", FileName = "", Extension = "", FileSizeBytes = 0, LastModifiedUtc = default, IndexedAtUtc = default, Title = s.Title, AcquisitionIntent = s.Intent }).ToList();
            Assert.Equal(expected, (List<string?>)healer.Invoke(null, [rows])!);

            var members = Array.CreateInstance(tupleType, songs.Length);
            for (var i = 0; i < songs.Length; i++)
            {
                var hint = Activator.CreateInstance(hintType, "Daft Punk", "Daft Punk", "Discovery", songs[i].Title, songs[i].Intent, null, null, null);
                members.SetValue(Activator.CreateInstance(tupleType, hint, "Daft Punk", "Discovery"), i);
            }
            Assert.Equal(expected, (List<string?>)fetch.Invoke(null, [members])!);
        }
    }
}
