using MusicHoarder.Api.CleanEdits;

namespace MusicHoarder.Api.Tests.CleanEdits;

public class QuietFramesTests
{
    [Fact]
    public void A_run_outside_this_preview_is_not_contradicted()
    {
        Assert.True(new EditionComparison.QuietFrames("other", 20, new bool[10]).Agrees(5, 10));
    }
}
