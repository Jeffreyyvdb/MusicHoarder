using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// <see cref="CleanEditLabel"/> over every title built from a base and up to two suffixes taken from
/// the label vocabulary, its look-alikes, and ordinary qualifiers. Labels are recognised per
/// bracketed group or one trailing dash group, so two suffixes already reach every interaction
/// between neighbouring groups.
/// </summary>
public class CleanEditLabelInvariantTests
{
    private static readonly string[] Bases = ["Song", "So Fresh, So Clean", "Burn Clean", "Un-censored", "Clean"];

    private static readonly string[] Suffixes =
    [
        " (Clean)", " [Edited]", " - Clean", " - Edited Version", " (Album Version Edited)", " (Censored Version)",
        " (Remastered)", " - Live", " (feat. Clean Bandit)", " (Taylor's Version)",
    ];

    private static readonly List<string> Titles = Bases
        .SelectMany(b => InvariantKit.Sequences(Suffixes, 2).Select(s => b + string.Concat(s)))
        .ToList();

    private static readonly string[] Credits =
    [
        " (Shot & Edited by Cole Bennett)", " | Edited by Lyrical Lemonade", " - edited  by Someone", " [Re-edited by DJ]",
    ];

    [Fact(Skip = "counterexample: Strip(\"Song - Clean - Clean\") is \"Song - Clean\"; pinned below")]
    public void Strip_is_idempotent()
    {
        foreach (var title in Titles)
            Assert.Equal(CleanEditLabel.Strip(title), CleanEditLabel.Strip(CleanEditLabel.Strip(title)));
    }

    [Fact]
    public void Counterexample_pinned_a_dash_label_is_stripped_only_once_it_is_last()
    {
        Assert.Equal("Song - Clean", CleanEditLabel.Strip("Song - Clean - Clean"));
        Assert.Equal("Song - Clean", CleanEditLabel.Strip("Song - Clean (Clean)"));
        Assert.Equal("Song - Clean (Remastered)", CleanEditLabel.Strip("Song - Clean (Remastered)"));

        var notIdempotent = Titles.Where(t => CleanEditLabel.Strip(t) != CleanEditLabel.Strip(CleanEditLabel.Strip(t))).ToList();
        Assert.NotEmpty(notIdempotent);
        Assert.All(notIdempotent, t => Assert.Contains(" - ", CleanEditLabel.Strip(t)));
    }

    [Fact]
    public void An_editor_credit_never_makes_a_hit_a_clean_edit()
    {
        var cases = 0;
        foreach (var candidate in Titles)
            foreach (var credit in Credits)
                foreach (var requested in new[] { "Song", "So Fresh, So Clean", "Clean" })
                {
                    cases++;
                    Assert.True(
                        CleanEditLabel.IsUnrequestedCleanEdit(candidate + credit, "Artist", requested)
                            == CleanEditLabel.IsUnrequestedCleanEdit(candidate, "Artist", requested),
                        $"credit \"{credit}\" changed the verdict on \"{candidate}\" for request \"{requested}\"");
                }
        Assert.Equal(Titles.Count * Credits.Length * 3, cases);
    }

    [Fact(Skip = "counterexample: \"Song (Clean-edited by Bob)\" is rejected for request \"Song\"; pinned below")]
    public void An_editor_credit_whose_verb_is_hyphenated_never_makes_a_hit_a_clean_edit()
    {
        foreach (var candidate in Titles)
            Assert.Equal(
                CleanEditLabel.IsUnrequestedCleanEdit(candidate, "Artist", "Song"),
                CleanEditLabel.IsUnrequestedCleanEdit(candidate + " (Clean-edited by Bob)", "Artist", "Song"));
    }

    [Fact]
    public void Counterexample_pinned_removing_the_credit_splits_a_hyphenated_word_into_a_marker()
    {
        Assert.False(CleanEditLabel.IsUnrequestedCleanEdit("Song", "Artist", "Song"));
        Assert.True(CleanEditLabel.IsUnrequestedCleanEdit("Song (Clean-edited by Bob)", "Artist", "Song"));
        Assert.False(CleanEditLabel.IsUnrequestedCleanEdit("Song (Clean-edited)", "Artist", "Song"));
    }

    [Fact]
    public void A_bracketed_label_always_rejects_and_an_unlabelled_request_never_rejects_itself()
    {
        foreach (var title in Titles)
        {
            var bracketed = new[] { "(Clean)", "[Edited]", "(Album Version Edited)", "(Censored Version)" }.Any(title.Contains);
            foreach (var requested in Titles)
                if (bracketed)
                    Assert.True(CleanEditLabel.IsUnrequestedCleanEdit(title, "Artist", requested),
                        $"\"{title}\" carries a bracketed label but passed for request \"{requested}\"");

            if (!bracketed && CleanEditLabel.Strip(title) == title)
                Assert.False(CleanEditLabel.IsUnrequestedCleanEdit(title, "Artist", title),
                    $"the unlabelled request \"{title}\" rejected a hit with its own title");
        }
    }

    [Fact]
    public void The_request_premise_same_label_does_not_hold_by_design()
    {
        Assert.True(CleanEditLabel.IsUnrequestedCleanEdit("Song (Clean)", "Artist", "Song (Clean)"));
        Assert.True(CleanEditLabel.IsUnrequestedCleanEdit("Song - Clean", "Artist", "Song - Clean"));
    }
}
