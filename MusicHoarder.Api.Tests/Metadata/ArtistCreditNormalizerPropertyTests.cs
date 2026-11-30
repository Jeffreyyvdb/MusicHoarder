using CsCheck;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Tests.Metadata;

public class ArtistCreditNormalizerPropertyTests
{
    private static readonly string[] JoinWords = ["feat", "ft", "featuring", "with", "and", "met", "en", "vs", "x"];

    private static readonly Gen<string> Word =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 1, 7], (head, tail) => head + tail)
            .Where(w => !JoinWords.Contains(w, StringComparer.OrdinalIgnoreCase));

    private static readonly Gen<string> Name = Word.Array[1, 3].Select(words => string.Join(' ', words));

    private static readonly Gen<string> Featuring = Gen.OneOf("feat.", "feat", "ft.", "Ft", "featuring", "with", "FEAT.");

    // A lead, a guest, and the guest credited bare, in parentheses or in brackets.
    private static readonly Gen<(string Lead, string Guest, string Credit)> FeaturingCredit =
        Gen.Select(Name, Featuring, Name, Gen.Int[0, 2], (lead, feat, guest, form) => (lead, guest, form switch
        {
            0 => $"{lead} {feat} {guest}",
            1 => $"{lead} ({feat} {guest})",
            _ => $"{lead} [{feat} {guest}]",
        }));

    [Fact]
    [Trait("Regression", "63d7a635")]
    public void A_featuring_credit_splits_into_its_lead_and_guest_and_never_into_the_featuring_word()
    {
        FeaturingCredit.Sample(c =>
        {
            var parts = ArtistCreditNormalizer.SplitArtists(c.Credit);

            Assert.Equal([c.Lead, c.Guest], parts);
            Assert.DoesNotContain(parts, ArtistCreditNormalizer.IsDelimiterToken);
        });
    }

    [Fact]
    [Trait("Regression", "63d7a635")]
    public void A_featuring_credit_never_keys_as_its_lead_artist_alone()
    {
        FeaturingCredit.Sample(c =>
            Assert.NotEqual(TitleNormalizer.NormalizeArtistKey(c.Lead), TitleNormalizer.NormalizeArtistKey(c.Credit)));
    }
}
