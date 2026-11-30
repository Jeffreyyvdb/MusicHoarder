using CsCheck;
using MusicHoarder.Api.Library;

namespace MusicHoarder.Api.Tests.Library;

public class AlbumGroupKeyPropertyTests
{
    private static readonly string[] JoinWords = ["feat", "ft", "featuring", "with", "x", "and"];

    private static readonly Gen<string> Name =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 1, 8], (head, tail) => head + tail)
            .Where(w => !JoinWords.Contains(w, StringComparer.OrdinalIgnoreCase))
            .Array[1, 3]
            .Select(words => string.Join(' ', words))
            .Where(n => !DestinationPathResolver.IsVariousArtistsSentinel(n));

    [Fact]
    [Trait("Regression", "#428")]
    public void Crediting_an_album_to_its_lead_artist_or_to_the_lead_with_collaborators_keys_it_the_same()
    {
        Gen.Select(Name, Gen.OneOf(" & ", ", ", " feat. ", " x ", "; "), Name.Array[1, 3]).Sample((lead, join, others) =>
        {
            var credit = lead + join + string.Join(join, others);
            Assert.Equal(AlbumGroupKey.ComputeArtistKey(lead), AlbumGroupKey.ComputeArtistKey(credit));
        });
    }
}
