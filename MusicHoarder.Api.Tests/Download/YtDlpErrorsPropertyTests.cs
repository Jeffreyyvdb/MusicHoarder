using CsCheck;
using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

public class YtDlpErrorsPropertyTests
{
    private static readonly Gen<string> Noise = Gen.String[Gen.Char[' ', '~'], 0, 2000];

    [Fact]
    [Trait("Regression", "#430")]
    public void The_last_line_of_stderr_survives_any_length_of_output_before_it()
    {
        Gen.Select(Noise, Gen.String[Gen.Char['a', 'z'], 1, 60]).Sample((before, error) =>
        {
            var fatal = $"ERROR: [youtube] {error}";
            Assert.EndsWith(fatal, YtDlpErrors.Tail($"{before}\n{fatal}\n"));
        });
    }

    [Fact]
    [Trait("Regression", "#430")]
    public void No_usable_formats_is_never_reported_as_a_problem_with_the_track()
    {
        var lines = Gen.String[Gen.Char['0', '9'], 1, 12].Array[0, 4];
        Gen.Select(lines, Gen.OneOf("Requested format is not available", "Only images are available"), lines)
            .Sample((before, signature, after) =>
            {
                var stderr = string.Join('\n', [.. before.Select(id => $"[youtube] {id}: Downloading"), $"ERROR: [youtube] x: {signature}", .. after]);
                Assert.Contains("Nothing is wrong with the track", YtDlpErrors.Classify(stderr));
            });
    }
}
