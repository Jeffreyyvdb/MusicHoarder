using CsCheck;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class SongSearchTextPropertyTests
{
    private const string Root = "/music";

    private static readonly Gen<string> Word =
        Gen.String[Gen.Char['a', 'z'], 3, 8].Select(s => char.ToUpperInvariant(s[0]) + s[1..])
            .Where(w => w is not "Feat"); // a credit starting "Feat " folds to nothing, so nothing is stripped

    private static readonly Gen<string> Title =
        Word.Array[1, 3].Select(words => string.Join(' ', words));

    // Hyphen-minus, Unicode hyphen, en dash, em dash, horizontal bar, minus sign.
    private static readonly Gen<char> Dash = Gen.OneOf('-', '‐', '–', '—', '―', '−');

    private static readonly Gen<(string Before, string After)> Spacing =
        Gen.OneOf((" ", " "), (" ", ""), ("", " "));

    [Fact]
    [Trait("Regression", "#94")]
    public void An_untagged_artist_dash_title_filename_searches_on_the_title_alone()
    {
        Gen.Select(Word, Word, Word, Gen.Bool, Dash, Spacing, Title)
            .Sample((first, second, album, fullArtistInFilename, dash, spacing, title) =>
            {
                var artist = $"{first} {second}";
                var lead = fullArtistInFilename ? artist : first;
                var song = new SongMetadata
                {
                    OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                    SourcePath = $"{Root}/{artist}/{album}/{lead}{spacing.Before}{dash}{spacing.After}{title}.mp3",
                    FileName = "x.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                };

                var (resolvedArtist, resolvedTitle) = SongSearchText.Resolve(song, Root);

                Assert.Equal(artist, resolvedArtist);
                Assert.Equal(title, resolvedTitle);
            });
    }

    [Fact]
    [Trait("Regression", "#148")]
    public void An_untagged_loose_download_searches_as_the_artist_and_title_its_file_name_spells()
    {
        Gen.Select(Title, Title, Title, Gen.OneOf(".mp3", ".flac", ".opus"))
            .Where(t => !string.Equals(t.Item1, t.Item2, StringComparison.OrdinalIgnoreCase))
            .Sample((category, artist, title, extension) =>
            {
                var song = new SongMetadata
                {
                    SourcePath = $"{Root}/{category}/{artist} - {title}{extension}",
                    FileName = $"{artist} - {title}{extension}",
                    Extension = extension,
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                };

                Assert.Equal((artist, title), SongSearchText.Resolve(song, Root));
            });
    }
}
