using System.Text;
using System.Text.Json;
using CsCheck;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

public class SongsEndpointsPropertyTests
{
    private static readonly Gen<string> Tag =
        Gen.String[Gen.Char['a', 'z'], 1, 12].Select(s => char.ToUpperInvariant(s[0]) + s[1..]);

    private static readonly Gen<(string Title, string Artist, string Album)> Tags = Gen.Select(Tag, Tag, Tag);

    [Fact]
    [Trait("Regression", "#109")]
    public void The_embedded_column_shows_the_original_snapshot_when_captured_and_the_live_tags_otherwise()
    {
        using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

        Gen.Select(Tags, Tags, Gen.Bool)
            .Sample((live, original, captured) =>
            {
                var song = new SongMetadata
                {
                    OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                    SourcePath = $"/source/{Guid.NewGuid():N}.mp3",
                    FileName = "x.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Title = live.Title,
                    Artist = live.Artist,
                    Album = live.Album,
                };
                if (captured)
                {
                    song.OriginalMetadataCaptured = true;
                    song.OriginalTitle = original.Title;
                    song.OriginalArtist = original.Artist;
                    song.OriginalAlbum = original.Album;
                }
                db.Songs.Add(song);
                db.SaveChanges();

                using var detail = JsonDocument.Parse(Written(SongsEndpoints.GetEnrichmentDetail(song.Id, db, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser)).GetAwaiter().GetResult()));
                var source = detail.RootElement.GetProperty("source");
                var expected = captured ? original : live;

                Assert.Equal(expected.Title, source.GetProperty("title").GetString());
                Assert.Equal(expected.Artist, source.GetProperty("artist").GetString());
                Assert.Equal(expected.Album, source.GetProperty("album").GetString());
            }, threads: 1, iter: 50);
    }

    private static string Written(IResult result)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        using var stream = new MemoryStream();
        http.Response.Body = stream;
        result.ExecuteAsync(http).GetAwaiter().GetResult();
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
