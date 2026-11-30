using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class DedupActionHistoryPropertyTests
{
    private static readonly DateTime Start = new(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Gen<string> Source = Gen.OneOf(DedupActionHistoryService.DedupSources);

    // One batch per entry, oldest first, each a few minutes after the last and touching one to three songs.
    private static readonly Gen<(string Source, int Songs)[]> Timeline =
        Gen.Select(Source, Gen.Int[1, 3]).Array[1, 40];

    [Fact]
    [Trait("Regression", "1b726685")]
    public Task The_newest_user_actions_are_listed_however_many_heals_followed_them() =>
        Gen.Select(Timeline, Gen.Int[1, 10]).SampleAsync(async (timeline, take) =>
        {
            await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
            for (var id = 1; id <= 3; id++)
                db.Songs.Add(Song(id));
            for (var i = 0; i < timeline.Length; i++)
            {
                for (var song = 1; song <= timeline[i].Songs; song++)
                    db.SongMetadataChanges.Add(Change(song, timeline[i].Source, Start.AddMinutes(5 * i)));
            }
            await db.SaveChangesAsync();

            var listed = await new DedupActionHistoryService(db, NullLogger<DedupActionHistoryService>.Instance)
                .ListAsync(take);

            var batches = timeline.Select((b, i) => (b.Source, At: Start.AddMinutes(5 * i))).Reverse().ToList();
            var heal = DedupActionHistoryService.NonRevertibleSource;
            Assert.Equal(
                batches.Where(b => b.Source != heal).Take(take).Select(b => b.At),
                listed.Where(a => a.Source != heal).Select(a => a.CreatedAtUtc));
            Assert.True(listed.Count(a => a.Source == heal) <= 3);
        });

    private static SongMetadataChange Change(int songId, string source, DateTime stamp) => new()
    {
        SongId = songId,
        FieldName = "AlbumArtist",
        OldValue = "Before",
        NewValue = "After",
        Source = source,
        Confidence = 1.0,
        CreatedAtUtc = stamp,
        AppliedAtUtc = stamp,
    };

    private static SongMetadata Song(int id) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/a/{id}.mp3",
        FileName = $"{id}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Test",
        Title = $"{id}",
    };
}
