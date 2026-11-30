using CsCheck;
using MusicHoarder.Api.CleanEdits;

namespace MusicHoarder.Api.Tests.CleanEdits;

public class ReferenceTitlePropertyTests
{
    private static readonly Gen<string> Name =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 2, 8], (head, tail) => head + tail);

    private static readonly Gen<char> DevanagariConsonant = Gen.Char['क', 'ह'];

    private static readonly Gen<char> DevanagariVowelSign = Gen.Char['ा', 'ौ'];

    private static readonly Gen<string> SupplementaryLetter =
        Gen.Int[0x20000, 0x2A6DF].Select(char.ConvertFromUtf32);

    [Fact]
    [Trait("Regression", "#810")]
    public void A_credit_naming_only_part_of_the_lead_artist_is_another_artist()
    {
        Gen.Select(Name, Name, Gen.Bool)
            .Where((first, last, _) => !string.Equals(first, last, StringComparison.OrdinalIgnoreCase))
            .Sample((first, last, keepLast) =>
                Assert.False(ReferenceTitle.SameArtist($"{first} {last}", keepLast ? last : first)));
    }

    [Fact]
    [Trait("Regression", "#810")]
    public void A_credit_naming_the_whole_lead_artist_beside_others_is_the_same_artist()
    {
        Gen.Select(Name, Name, Name)
            .Sample((first, last, other) =>
                Assert.True(ReferenceTitle.SameArtist($"{first} {last}", $"{other} & {first} {last}")));
    }

    [Fact]
    [Trait("Regression", "#810")]
    public void Devanagari_titles_that_differ_only_in_a_vowel_sign_never_normalize_alike()
    {
        Gen.Select(DevanagariConsonant.Array[1, 4], DevanagariVowelSign.Array[4], Gen.Int[0, 3], DevanagariVowelSign)
            .Where((consonants, signs, at, swapped) => at < consonants.Length && signs[at] != swapped)
            .Sample((consonants, signs, at, swapped) =>
            {
                var original = string.Concat(consonants.Select((c, i) => $"{c}{signs[i]}"));
                var variant = string.Concat(consonants.Select((c, i) => $"{c}{(i == at ? swapped : signs[i])}"));
                Assert.NotEqual(ReferenceTitle.Normalize(original), ReferenceTitle.Normalize(variant));
            });
    }

    [Fact]
    [Trait("Regression", "#810")]
    public void A_title_of_letters_beyond_the_basic_plane_normalizes_to_itself()
    {
        SupplementaryLetter.Array[1, 6]
            .Select(letters => string.Concat(letters))
            .Sample(title => Assert.Equal(title, ReferenceTitle.Normalize(title)));
    }
}
