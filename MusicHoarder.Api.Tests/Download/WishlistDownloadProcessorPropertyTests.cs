using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Download;

public class WishlistDownloadProcessorPropertyTests
{
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    private static readonly Gen<string> Name = Gen.Select(
        Gen.Char["ABCÉ¥$Ø"], Gen.String[Gen.Char["abcdeéøü$ "], 1, 10],
        (head, tail) => (head + tail).Trim());

    private static readonly Gen<string> Credit = Gen.OneOf(
        Name, Gen.Select(Name, Name, (a, b) => $"{a}, {b}"), Gen.Select(Name, Name, (a, b) => $"{a} feat. {b}"));

    [Fact]
    [Trait("Regression", "#244")]
    public void A_downloaded_file_carries_the_wishlist_identity_it_was_requested_for_whatever_the_downloader_wrote()
    {
        Gen.Select(Credit, Name, Name.Null(), Gen.OneOf("silence.mp3", "silence.opus", "silence.flac", "silence.m4a"))
            .Sample((artist, title, album, fixture) =>
            {
                var path = Path.Combine(Path.GetTempPath(), $"mh-wishprop-{Guid.NewGuid():N}{Path.GetExtension(fixture)}");
                File.Copy(Path.Combine(FixtureDir, fixture), path);
                try
                {
                    using (var junk = TagLib.File.Create(path))
                    {
                        junk.Tag.Performers = ["Some YouTube Channel"];
                        junk.Tag.Title = $"{artist} - {title} (Official Audio)";
                        junk.Save();
                    }

                    using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                        .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                        .Options);
                    db.WishlistItems.Add(new WishlistItem
                    {
                        OwnerUserId = WellKnownUsers.OwnerId,
                        SpotifyTrackId = "track-1",
                        Title = title,
                        Artist = artist,
                        Album = album,
                        DurationMs = 200_000,
                        Status = WishlistItemStatus.Pending,
                        CreatedAtUtc = DateTime.UtcNow,
                        UpdatedAtUtc = DateTime.UtcNow,
                    });
                    db.SaveChanges();

                    Processor(new Provider(path)).ProcessBatchAsync(db, WellKnownUsers.OwnerId, default).GetAwaiter().GetResult();

                    using var file = TagLib.File.Create(path);
                    Assert.Equal([artist], file.Tag.Performers);
                    Assert.Equal(title, file.Tag.Title);
                    Assert.Equal(album ?? title, file.Tag.Album);
                    Assert.Equal([ArtistCreditNormalizer.GetPrimaryArtist(artist)!], file.Tag.AlbumArtists);
                }
                finally
                {
                    File.Delete(path);
                }
            }, iter: 40);
    }

    private static WishlistDownloadProcessor Processor(IDownloadProvider provider)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            DownloadDirectory = "/downloads",
            DownloadProvider = "fake",
            DownloadConcurrency = 1,
            WishlistDownloadBatchSize = 20,
        });
        return new WishlistDownloadProcessor(
            [provider],
            new DownloadProgressTracker(),
            new FakeMusicVideoDownloader(),
            new MusicVideoChannel(),
            new FakeDownloadArtworkEmbedder(),
            new MusicHoarder.Api.Assets.AudioAssetRegistry(options, TimeProvider.System, NullLogger<MusicHoarder.Api.Assets.AudioAssetRegistry>.Instance),
            TestDownloadedSongRows.Create(),
            options,
            NullLogger<WishlistDownloadProcessor>.Instance);
    }

    private sealed class Provider(string producedFile) : IDownloadProvider
    {
        public string Name => "fake";

        public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
            => Task.FromResult(DownloadResult.Ok(producedFile));
    }
}
