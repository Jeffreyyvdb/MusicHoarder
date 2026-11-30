using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;

namespace MusicHoarder.Api.Tests.Persistence;

public class RebuildOnMetadataChangeInterceptorPropertyTests
{
    private static readonly (string Field, Action<SongMetadata, string?> Set)[] Edits =
    [
        ("Title", (s, v) => s.Title = v),
        ("Artist", (s, v) => s.Artist = v),
        ("AlbumArtist", (s, v) => s.AlbumArtist = v),
        ("Album", (s, v) => s.Album = v),
        ("Year", (s, v) => s.Year = v is null ? null : 1990 + v.Length),
        ("Genre", (s, v) => s.Genre = v),
        ("Label", (s, v) => s.Label = v),
        ("Composer", (s, v) => s.Composer = v),
        ("Isrc", (s, v) => s.Isrc = v),
        ("SyncedLyrics", (s, v) => s.SyncedLyrics = v is null ? null : $"[00:01.00] {v}"),
        ("PlainLyrics", (s, v) => s.PlainLyrics = v),
        ("Copyright", (s, v) => s.Copyright = v),
        ("LikedAtUtc", (s, v) => s.LikedAtUtc = v is null ? null : DateTime.UnixEpoch),
    ];

    [Fact]
    [Trait("Regression", "#175")]
    public void A_built_track_whose_written_tags_change_is_queued_for_a_re_tag()
    {
        var edit = Gen.Select(Gen.Int[0, Edits.Length - 1], Gen.OneOf<string?>(null, "late", "later words"));
        edit.Array[1, 4].Sample(edits =>
        {
            using var db = NewContext();
            var song = Song();
            db.Songs.Add(song);
            db.SaveChanges();
            song.MarkBuildDone("/dest/Artist/Album/01 - Title.mp3");
            db.SaveChanges();

            var before = WrittenTagSet.From(song, AlbumIdentity.FromSong(song));
            foreach (var (index, value) in edits)
                Edits[index].Set(song, value);
            var after = WrittenTagSet.From(song, AlbumIdentity.FromSong(song));
            db.SaveChanges();

            if (before != after)
                Assert.NotEqual(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        });
    }

    private static SongMetadata Song() => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = "/src/track.mp3",
        FileName = "track.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1234L,
        LastModifiedUtc = new DateTime(2026, 1, 1),
        IndexedAtUtc = new DateTime(2026, 1, 1),
        Artist = "Artist",
        AlbumArtist = "Artist",
        Album = "Album",
        Title = "Title",
        Year = 2020,
        EnrichmentStatus = EnrichmentStatus.Matched,
    };

    private static MusicHoarderDbContext NewContext()
    {
        var interceptor = new RebuildOnMetadataChangeInterceptor(new StaticOptionsMonitor(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            AutoStartPipeline = true,
        }));
        return new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(interceptor)
            .Options);
    }

    private sealed class StaticOptionsMonitor(MusicEnricherOptions value) : IOptionsMonitor<MusicEnricherOptions>
    {
        public MusicEnricherOptions CurrentValue => value;
        public MusicEnricherOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MusicEnricherOptions, string?> listener) => null;
    }
}
