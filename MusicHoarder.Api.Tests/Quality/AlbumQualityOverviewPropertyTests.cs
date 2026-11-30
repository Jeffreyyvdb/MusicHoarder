using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Quality;

public class AlbumQualityOverviewPropertyTests
{
    private static readonly (string Artist, string Album)[] Albums =
    [
        ("Daft Punk", "Discovery"), ("Daft Punk", "Homework"), ("Air", "Moon Safari"),
        ("Air", "Talkie Walkie"), ("Justice", "Cross"),
    ];

    private static readonly CurrentUser[] Accounts =
        [TestCurrentUserAccessor.OwnerUser, TestCurrentUserAccessor.DemoUser, TestCurrentUserAccessor.FriendUser];

    /// <summary>Which albums the catalog has fetched, and each song as (owner, album), all by index.</summary>
    private static readonly Gen<(bool[] Fetched, (int Owner, int Album)[] Songs)> Library = Gen.Select(
        Gen.Bool.Array[Albums.Length],
        Gen.Select(Gen.Int[0, Accounts.Length - 1], Gen.Int[0, Albums.Length - 1]).Array[0, 8]);

    [Fact]
    [Trait("Regression", "a6d0577c")]
    public Task The_coverage_total_counts_only_fetched_albums_the_caller_owns_matched_tracks_of() =>
        Library.SampleAsync(async library =>
        {
            var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
            await using (var seed = new MusicHoarderDbContext(options))
            {
                seed.CanonicalAlbums.AddRange(Albums.Select((a, i) => new CanonicalAlbum
                {
                    Id = i + 1,
                    ArtistKey = TitleNormalizer.NormalizeForSearch(a.Artist),
                    AlbumKey = TitleNormalizer.NormalizeForSearch(a.Album),
                    Status = library.Fetched[i] ? CanonicalAlbumStatus.Fetched : CanonicalAlbumStatus.NotFound,
                }));
                seed.Songs.AddRange(library.Songs.Select((s, i) => new SongMetadata
                {
                    OwnerUserId = Accounts[s.Owner].Id,
                    SourcePath = $"/{i}.flac",
                    FileName = $"{i}.flac",
                    Extension = ".flac",
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Artist = Albums[s.Album].Artist,
                    Album = Albums[s.Album].Album,
                    EnrichmentStatus = EnrichmentStatus.Matched,
                }));
                await seed.SaveChangesAsync();
            }

            for (var account = 0; account < Accounts.Length; account++)
            {
                await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(Accounts[account]));
                var owned = library.Songs.Where(s => s.Owner == account).Select(s => s.Album).ToHashSet();
                Assert.Equal(
                    owned.Count(album => library.Fetched[album]),
                    await AlbumQualityEndpoints.CountGradeableAsync(db, CancellationToken.None));
            }
        });
}
