using CsCheck;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Matching;
using static MusicHoarder.Api.Tests.Artists.ArtistTestKit;

namespace MusicHoarder.Api.Tests.Artists;

public class ArtistSongsPropertyTests
{
    private static readonly Dictionary<char, string> Accented = new()
    {
        ['a'] = "áàä", ['e'] = "éèë", ['i'] = "íï", ['o'] = "óö", ['u'] = "úü", ['c'] = "ç", ['n'] = "ñ",
    };

    private static readonly Gen<string> Name =
        Gen.String[Gen.Char['a', 'z'], 2, 7].Array[1, 2].Select(words => string.Join(' ', words));

    /// <summary>The same name with letters accented or capitalised and punctuation slipped between them.</summary>
    private static Gen<string> Respelled(string name) =>
        Gen.Int[0, 3].Array[name.Length].Select(choices => string.Concat(name.Select((c, i) => choices[i] switch
        {
            0 when Accented.TryGetValue(c, out var marks) => marks[i % marks.Length].ToString(),
            1 => char.ToUpperInvariant(c).ToString(),
            2 when c != ' ' => c + "/",
            3 when c != ' ' => c + ".",
            _ => c.ToString(),
        })));

    [Fact]
    [Trait("Regression", "37df3c45")]
    public Task An_owned_song_is_found_under_any_spelling_that_folds_to_the_same_name() =>
        Name.SelectMany(name => Respelled(name).Select(other => (name, other)))
            .Where(p => TitleNormalizer.NormalizeForSearch(p.name) is { Length: > 0 } key && key == TitleNormalizer.NormalizeForSearch(p.other))
            .Select(Gen.Bool, (p, taggedRespelled) => taggedRespelled ? (Tagged: p.other, Asked: p.name) : (Tagged: p.name, Asked: p.other))
            .SampleAsync(async spelling =>
            {
                await using var db = NewContext();
                db.Songs.Add(Song("Halo", "Album", albumArtist: spelling.Tagged));
                await db.SaveChangesAsync();

                var found = await ArtistSongs.LoadAsync(db.Songs, spelling.Asked, default);

                Assert.Single(found);
            });
}
