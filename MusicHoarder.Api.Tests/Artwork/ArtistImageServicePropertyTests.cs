using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Artwork;

public class ArtistImageServicePropertyTests
{
    private static readonly string[] Names =
        ["Daft Punk", "Air", "Justice", "Some Guest", "Phoenix", "Cassius", "Daft", "Made Up Band"];

    private static readonly Guid[] Owners = [TestUsers.OwnerId, TestUsers.SecondFriendId];

    /// <summary>A song: its owner, artist, and an optional second discrete credit, all by index.</summary>
    private static readonly Gen<(int Owner, int Artist, int Guest)[]> Library =
        Gen.Select(Gen.Int[0, Owners.Length - 1], Gen.Int[0, Names.Length - 1], Gen.Int[-1, Names.Length - 1]).Array[0, 5];

    [Fact]
    [Trait("Regression", "ec2f6d35")]
    [Trait("Regression", "7c3b6d87")]
    public Task A_portrait_lookup_is_queued_exactly_for_names_credited_in_some_library() =>
        Gen.Select(Library, Gen.OneOf(Names), Gen.OneOf<Func<string, string>>(n => n, n => n.ToUpperInvariant(), n => $" {n} "))
            .SampleAsync(async (library, asked, spell) =>
            {
                await using var db = new MusicHoarderDbContext(
                    new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
                    new TestCurrentUserAccessor(TestCurrentUserAccessor.FriendUser));
                db.Songs.AddRange(library.Select((s, i) => new SongMetadata
                {
                    OwnerUserId = Owners[s.Owner],
                    SourcePath = $"/{i}.mp3",
                    FileName = $"{i}.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Artist = Names[s.Artist],
                    Artists = s.Guest < 0 ? null : $"{Names[s.Artist]}; {Names[s.Guest]}",
                }));
                await db.SaveChangesAsync();
                var known = new KnownArtistIndex();
                await known.RefreshAsync(db, default);
                var prefetcher = new RecordingPrefetcher();
                var service = new ArtistImageService(
                    db, null!, null!, null!, known, prefetcher,
                    Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/s", DestinationDirectory = "/d" }),
                    NullLogger<ArtistImageService>.Instance);

                var lookup = await service.LookupAsync(spell(asked));

                var credited = library.Any(s => Names[s.Artist] == asked || (s.Guest >= 0 && Names[s.Guest] == asked));
                Assert.Equal(credited, lookup.Pending);
                Assert.Equal(credited, prefetcher.Queued.Count == 1);
            });

    private sealed class RecordingPrefetcher : IArtistImagePrefetcher
    {
        public List<string> Queued { get; } = [];
        public void Enqueue(string name) => Queued.Add(name);
        public Task<string?> ReadAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult<string?>(null);
        public void Release(string name) { }
        public int PendingCount => Queued.Count;
    }
}
