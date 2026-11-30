using CsCheck;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class MetadataMergerPropertyTests
{
    private static readonly Gen<string> Name =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 3, 9], (head, tail) => head + tail);

    private static readonly Gen<string> Text = Gen.OneOf(Name, Gen.OneOf("Unknown Artist", "Untitled", "Track 03", "07", "x"));

    private sealed record Identity(string Album, string AlbumArtist, int Year, int TotalDiscs, string ReleaseId, string ReleaseGroupId);

    private static readonly Gen<Identity> AlbumIdentity = Gen.Select(
        Name, Name, Gen.Int[1960, 2026], Gen.Int[1, 3], Gen.Guid, Gen.Guid,
        (album, albumArtist, year, discs, release, group) =>
            new Identity(album, albumArtist, year, discs, release.ToString(), group.ToString()));

    [Fact]
    [Trait("Regression", "#685")]
    public void A_match_never_changes_an_album_identity_the_split_healer_corrected()
    {
        Gen.Select(AlbumIdentity, AlbumIdentity, Name, Name)
            .Sample((healed, offered, artist, title) =>
            {
                var song = Song(artist, title);
                song.Album = healed.Album;
                song.AlbumArtist = healed.AlbumArtist;
                song.Year = healed.Year;
                song.TotalDiscs = healed.TotalDiscs;
                song.MusicBrainzReleaseId = healed.ReleaseId;
                song.MusicBrainzReleaseGroupId = healed.ReleaseGroupId;
                song.AlbumIdentityHealedAtUtc = DateTime.UtcNow;

                MetadataMerger.ApplyMatch(song, Winner(artist, title, offered), 0.99, 3, 0.9, warningsJson: null,
                    corroboratedFields: new HashSet<string>(["Album", "Year", "TotalDiscs"]));

                Assert.Equal(
                    healed,
                    new Identity(song.Album!, song.AlbumArtist!, song.Year!.Value, song.TotalDiscs!.Value,
                        song.MusicBrainzReleaseId!, song.MusicBrainzReleaseGroupId!));
            });
    }

    [Fact]
    [Trait("Regression", "#685")]
    public void Applying_the_same_match_again_changes_nothing()
    {
        Gen.Select(Gen.Select(Text, Text, Text), Gen.Select(Text, Text, Text), AlbumIdentity, Gen.Int[1, 3], Gen.Double[0.5, 1.0])
            .Sample((held, offeredText, offered, providers, confidence) =>
            {
                var song = Song(held.Item1, held.Item2);
                song.Album = held.Item3;
                var winner = Winner(offeredText.Item1, offeredText.Item2, offered with { Album = offeredText.Item3 });

                MetadataMerger.ApplyMatch(song, winner, confidence, providers, 0.9, warningsJson: null);
                var again = MetadataMerger.ApplyMatch(song, winner, confidence, providers, 0.9, warningsJson: null);

                Assert.DoesNotContain(again, change => change.Applied);
            });
    }

    private static EnrichmentProviderResult Winner(string artist, string title, Identity album) =>
        new(artist, album.AlbumArtist, title, album.Year, null, null, album.ReleaseId, null, null, null,
            "TestProvider", 0.9, [], EnrichmentStatus.Matched,
            Album: album.Album, MusicBrainzReleaseGroupId: album.ReleaseGroupId, TotalDiscs: album.TotalDiscs);

    private static SongMetadata Song(string artist, string title) => new()
    {
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        SourcePath = "/x.mp3",
        FileName = "x.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = artist,
        Title = title,
        EnrichmentStatus = EnrichmentStatus.Pending,
    };
}
