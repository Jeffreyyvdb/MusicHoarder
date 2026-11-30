using CsCheck;
using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Tests.Metadata;

public class CleanEditLabelPropertyTests
{
    internal static readonly Gen<string> Word =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 2, 8], (head, tail) => head + tail);

    private static readonly Gen<string> TitleWord = Gen.Frequency((4, Word), (1, Gen.OneOf("Clean", "Edited", "Censored")));

    private static readonly Gen<string> Title = TitleWord.Array[1, 4].Select(words => string.Join(' ', words));

    internal static readonly Gen<string> Label = Gen.Select(
        Gen.OneOf("Clean", "Clean Version", "Clean Edit", "Edited", "Edited Version", "Censored", "Censored Version",
            "Original Clean", "Album Version Edited", "Clean Album Version"),
        Gen.Bool,
        Gen.Bool,
        (label, square, upper) =>
        {
            var bracketed = square ? $"[{label}]" : $"({label})";
            return upper ? bracketed.ToUpperInvariant() : bracketed;
        });

    private static readonly string[] MarkerWords = ["clean", "censored", "edited"];

    [Fact]
    [Trait("Regression", "#778")]
    public void A_search_hit_with_a_bracketed_clean_label_is_a_clean_edit_even_when_the_title_has_the_word()
    {
        Gen.Select(Word, Title, Label)
            .Sample((artist, title, label) =>
                Assert.True(CleanEditLabel.IsUnrequestedCleanEdit($"{artist} - {title} {label}", artist, title)));
    }

    [Fact]
    [Trait("Regression", "#778")]
    public void A_video_editors_credit_or_an_uncensored_tag_never_marks_the_original_as_a_clean_edit()
    {
        Gen.Select(Word, Word.Array[1, 3], Word, Gen.OneOf("Shot & Edited by", "Edited by", "Shot and edited by"), Gen.OneOf("Un-censored", "UN-CENSORED", "un-censored"))
            .Where((_, _, editor, _, _) => !MarkerWords.Contains(editor.ToLowerInvariant()))
            .Sample((artist, titleWords, editor, credit, uncensored) =>
            {
                var title = string.Join(' ', titleWords);
                Assert.False(CleanEditLabel.IsUnrequestedCleanEdit($"{artist} - {title} (Official Video) {credit} {editor}", artist, title));
                Assert.False(CleanEditLabel.IsUnrequestedCleanEdit($"{artist} - {title} {uncensored}", artist, title));
            });
    }
}
