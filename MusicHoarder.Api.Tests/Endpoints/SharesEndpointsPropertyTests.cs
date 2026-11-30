using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

public class SharesEndpointsPropertyTests
{
    private sealed record Lyrics(
        string? Synced, string? Plain, string? TranscribedSynced, string? TranscribedPlain, PreferredLyricsSource Preferred);

    private static readonly Gen<Lyrics> LyricsGen = Gen.Select(
        Gen.OneOf<string?>(null, "", "[00:01.00] lrclib line"),
        Gen.OneOf<string?>(null, "", "lrclib line"),
        Gen.OneOf<string?>(null, "", "[00:01.00] ai line"),
        Gen.OneOf<string?>(null, "", "ai line"),
        Gen.Enum<PreferredLyricsSource>(),
        (synced, plain, aiSynced, aiPlain, preferred) => new Lyrics(synced, plain, aiSynced, aiPlain, preferred));

    [Fact]
    [Trait("Regression", "#319")]
    public void A_shared_song_with_any_lyrics_serves_one_whole_version_of_them()
    {
        LyricsGen.Sample(lyrics =>
        {
            var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .Options;
            using (var seed = new MusicHoarderDbContext(options))
            {
                seed.Songs.Add(Song(lyrics));
                seed.SongShares.Add(new SongShare
                {
                    Id = 1,
                    OwnerUserId = TestUsers.OwnerId,
                    SongId = 1,
                    Scope = ShareScope.Song,
                    Token = "tok",
                    CreatedAtUtc = DateTime.UtcNow,
                });
                seed.SaveChanges();
            }

            using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(user: null));
            var result = SharesEndpoints.GetSharedSongLyrics("tok", 1, db, CancellationToken.None).GetAwaiter().GetResult();
            var body = result.GetType().GetProperty("Value")!.GetValue(result)!;
            var served = (Synced: Read(body, "Synced"), Plain: Read(body, "Plain"));

            Assert.Contains(served, new[]
            {
                (lyrics.Synced, lyrics.Plain),
                (lyrics.TranscribedSynced, lyrics.TranscribedPlain),
            });
            var anyWords = new[] { lyrics.Synced, lyrics.Plain, lyrics.TranscribedSynced, lyrics.TranscribedPlain }
                .Any(text => !string.IsNullOrWhiteSpace(text));
            Assert.Equal(anyWords, !string.IsNullOrWhiteSpace(served.Synced) || !string.IsNullOrWhiteSpace(served.Plain));
        });
    }

    private static string? Read(object body, string property)
        => (string?)body.GetType().GetProperty(property)!.GetValue(body);

    private static SongMetadata Song(Lyrics lyrics) => new()
    {
        Id = 1,
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = "/music/1.mp3",
        FileSizeBytes = 1000,
        FileName = "1.mp3",
        Extension = ".mp3",
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Album = "Discovery",
        Artist = "Daft Punk",
        Title = "One More Time",
        SyncedLyrics = lyrics.Synced,
        PlainLyrics = lyrics.Plain,
        TranscribedSyncedLyrics = lyrics.TranscribedSynced,
        TranscribedPlainLyrics = lyrics.TranscribedPlain,
        PreferredLyricsSource = lyrics.Preferred,
    };
}
