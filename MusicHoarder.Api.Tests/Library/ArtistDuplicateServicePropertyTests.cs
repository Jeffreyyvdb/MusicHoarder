using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class ArtistDuplicateServicePropertyTests
{
    private const double SpellingThreshold = 92;
    private const double IdentityFloor = 70;

    private static readonly Gen<string> Name = Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 3, 9], (head, tail) => head + tail)
        .Array[1, 2]
        .Select(words => string.Join(' ', words));

    private static bool LookAlike(string a, string b) =>
        (FuzzyTextMatch.RatioPreNormalized(
            TitleNormalizer.NormalizeForSearch(a), TitleNormalizer.NormalizeForSearch(b), a, b) ?? 0) >= IdentityFloor;

    [Fact]
    [Trait("Regression", "#462")]
    public void Artists_whose_names_do_not_look_alike_are_never_one_suggestion_however_their_ids_overlap()
    {
        Gen.Select(Name.HashSet[2, 6], Gen.Bool, Gen.Guid).Sample((names, withPlaceholder, strayId) =>
        {
            var artists = names.ToList();
            if (artists.Any(a => artists.Any(b => a != b && LookAlike(a, b))))
                return;
            if (withPlaceholder)
                artists.Add("Various Artists");

            // Every name carries the same MusicBrainz id, the way an elected album artist keeps the previous row's.
            var songs = artists.Select((artist, i) => Song(i + 1, artist, strayId.ToString())).ToList();

            var report = ArtistDuplicateService.Detect(songs, [], SpellingThreshold, IdentityFloor, maxIdBlock: 50);

            Assert.Empty(report.Clusters);
        });
    }

    private static SongMetadata Song(int id, string artist, string mbid) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/s/{id}.mp3",
        FileName = $"{id}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = $"Song {id}",
        Artist = artist,
        AlbumArtist = artist,
        AlbumArtistMusicBrainzId = mbid,
        Artists = artist,
        ArtistMusicBrainzIds = mbid,
    };
}
