using CsCheck;
using MusicHoarder.Api.Soulseek;

namespace MusicHoarder.Api.Tests.Soulseek;

public class SoulseekSearchQueryPropertyTests
{
    private static readonly HashSet<string> SeparatorWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "x", "ft", "feat", "featuring",
    };

    private static readonly Gen<string> Word = Gen.String[Gen.Char['a', 'z'], 3, 8]
        .Where(w => !SeparatorWords.Contains(w));

    private static readonly Gen<string> Name = Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 3, 8], (head, tail) => head + tail)
        .Where(w => !SeparatorWords.Contains(w));

    private static readonly Gen<string> ArtistName = Gen.OneOf(Name, Gen.Select(Name, Name, (a, b) => $"{a} {b}"));

    private static readonly Gen<string> Title = Word.Array[1, 4].Select(words => string.Join(' ', words));

    private static readonly Gen<string> CreditSeparator =
        Gen.OneOf(", ", "; ", " / ", " & ", " x ", " feat. ", " ft. ", " featuring ");

    [Fact]
    [Trait("Regression", "#318")]
    public void A_multi_artist_credit_searches_as_its_first_artist_alone()
    {
        Gen.Select(ArtistName, CreditSeparator, ArtistName.Array[1, 3], Title)
            .Sample((primary, separator, others, title) =>
            {
                var credit = primary + separator + string.Join(separator, others);
                Assert.Equal(SoulseekSearchQuery.Build(primary, title), SoulseekSearchQuery.Build(credit, title));
            });
    }

    [Fact]
    [Trait("Regression", "#318")]
    public void Featured_guests_and_edition_brackets_never_reach_the_query()
    {
        var decoration = Gen.OneOf(
            Name.Select(guest => $" (feat. {guest})"),
            Name.Select(guest => $" [feat. {guest}]"),
            Name.Select(edition => $" [{edition} Edition]"),
            Name.Select(edition => $" ({edition} Remix)"));

        Gen.Select(ArtistName, Title, decoration)
            .Sample((artist, title, suffix) =>
            {
                var query = SoulseekSearchQuery.Build(artist, title + suffix);
                Assert.Equal(SoulseekSearchQuery.Build(artist, title), query);
                Assert.DoesNotContain('(', query);
                Assert.DoesNotContain('[', query);
            });
    }
}
