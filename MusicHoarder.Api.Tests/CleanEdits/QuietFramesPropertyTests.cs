using CsCheck;
using MusicHoarder.Api.CleanEdits;

namespace MusicHoarder.Api.Tests.CleanEdits;

public class QuietFramesPropertyTests
{
    private const int Margin = 6;

    private static readonly Gen<bool> MostlyQuiet = Gen.Int[0, 3].Select(roll => roll != 0);

    private static readonly Gen<bool> SometimesQuiet = Gen.Int[0, 2].Select(roll => roll == 0);

    [Fact]
    [Trait("Regression", "#805")]
    public void Every_muted_run_is_mostly_quiet_frames_and_at_least_five_of_them()
    {
        Gen.Select(Gen.Int[0, 20], SometimesQuiet.Array[10, 80])
            .Sample((from, quiet) =>
            {
                foreach (var (start, end) in new EditionComparison.QuietFrames("other", from, quiet).Runs())
                {
                    var quietFrames = quiet[(start - from)..(end - from)].Count(q => q);
                    Assert.True(quietFrames >= 5, $"run {start}..{end} has {quietFrames} quiet frames");
                    Assert.True(2 * quietFrames >= end - start, $"run {start}..{end} is only {quietFrames} quiet frames");
                }
            });
    }

    [Fact]
    [Trait("Regression", "#810")]
    public void A_preview_quiet_only_around_a_run_never_agrees_with_it()
    {
        Gen.Select(Gen.Int[5, 12], MostlyQuiet.Array[2 * Margin])
            .Sample((length, outside) =>
            {
                var quiet = new bool[Margin + length + Margin];
                for (var i = 0; i < Margin; i++)
                {
                    quiet[i] = outside[i];
                    quiet[Margin + length + i] = outside[Margin + i];
                }
                var frames = new EditionComparison.QuietFrames("other", 0, quiet);
                Assert.False(frames.Agrees(Margin, Margin + length));
            });
    }

    [Fact]
    [Trait("Regression", "#810")]
    public void A_run_heard_quiet_in_full_up_to_two_frames_off_agrees()
    {
        Gen.Select(Gen.Int[5, 12], Gen.Int[-2, 2])
            .Sample((length, shift) =>
            {
                var quiet = new bool[Margin + length + Margin];
                for (var f = Margin + shift; f < Margin + shift + length; f++)
                    quiet[f] = true;
                var frames = new EditionComparison.QuietFrames("other", 0, quiet);
                Assert.True(frames.Agrees(Margin, Margin + length));
            });
    }
}
