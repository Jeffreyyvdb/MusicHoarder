using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public sealed class StoredGenreCleanupTests
{
    private const string Junk = "Offizielle Charts; Pop; 5+ Wochen";

    [PostgresFact]
    public async Task Removes_the_labels_that_are_no_genre_and_keeps_what_the_user_typed()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var interceptor = new RebuildOnMetadataChangeInterceptor(new FixedOptions(new() { AutoStartPipeline = true }));

        var mixed = Song(1, Junk, answer: Junk);
        // Its answer is gone; the change log still says where the label came from.
        var onlyJunk = Song(2, "Offizielle Charts", answer: null);
        var clean = Song(3, "Hip Hop; Contemporary R&B", answer: "Hip Hop; Contemporary R&B");
        // "Road Trip" is the user's, the chart tag was already there; the song has been unlocked since.
        var edited = Song(4, "Road Trip; Offizielle Charts; Pop", answer: "Offizielle Charts; Pop");
        // Was "Road Trip" when it was played, and was edited to Pop afterwards.
        var editedLater = Song(5, "Pop", answer: "Pop");
        var building = Song(6, Junk, answer: Junk);
        building.LibraryBuildStatus = LibraryBuildStatus.Copied;
        // MusicBrainz gave another song the label the user typed on editedLater.
        var otherRoadTrip = Song(7, "Pop", answer: "Road Trip; Pop");
        SongMetadata[] all = [mixed, onlyJunk, clean, edited, editedLater, building];

        await using (var db = database.NewContext())
        {
            db.Songs.AddRange([.. all, otherRoadTrip]);
            await db.SaveChangesAsync();
            db.SongMetadataChanges.Add(new SongMetadataChange
            {
                SongId = onlyJunk.Id, FieldName = "Genre", NewValue = Junk, Source = "MusicBrainzWeb",
                CreatedAtUtc = DateTime.UtcNow,
            });
            const int gone = 999_999;
            foreach (var (id, genre) in all.Where(s => s != editedLater).Select(s => (s.Id, s.Genre!))
                .Append((editedLater.Id, "Road Trip")).Append((gone, "Road Trip; " + Junk)))
            {
                var tags = new SongTags("t", null, null, null, genre, null);
                db.ListeningEvents.Add(ListeningEvent.From(WellKnownUsers.OwnerId, id, tags, DateTime.UtcNow));
                db.SongSkips.Add(SongSkip.From(WellKnownUsers.OwnerId, Guid.NewGuid(), id, tags, DateTime.UtcNow, null, SkipSource.App));
            }
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, interceptor))
        {
            var first = await StoredGenreCleanup.RunAsync(db, retagBuiltFiles: true);
            Assert.Equal((3, 4, 4), (first.Songs, first.Plays, first.Skips));
            Assert.Equal(["5+ Wochen", "Offizielle Charts"], first.RemovedLabels);
        }

        await using (var db = database.NewContext())
        {
            var songs = await db.Songs.IgnoreQueryFilters().OrderBy(s => s.SourcePath).ToListAsync();
            Assert.Equal(["Pop", null, "Hip Hop; Contemporary R&B", "Road Trip; Pop", "Pop", Junk, "Pop"], songs.Select(s => s.Genre));
            // Re-tagged in place: still in the library, with the date it was added.
            Assert.Equal(
                [LibraryBuildStatus.Pending, LibraryBuildStatus.Pending, LibraryBuildStatus.Done, LibraryBuildStatus.Pending,
                    LibraryBuildStatus.Done, LibraryBuildStatus.Copied, LibraryBuildStatus.Done],
                songs.Select(s => s.LibraryBuildStatus));
            Assert.All(songs, s => Assert.NotNull(s.DestinationPath));
            Assert.All(songs, s => Assert.NotNull(s.LibraryBuiltAtUtc));
            songs[5].LibraryBuildStatus = LibraryBuildStatus.Done;
            await db.SaveChangesAsync();
        }

        await using (var db = database.NewContext(null, interceptor))
        {
            var second = await StoredGenreCleanup.RunAsync(db, retagBuiltFiles: true);
            Assert.Equal((1, 1, 1), (second.Songs, second.Plays, second.Skips));
            var third = await StoredGenreCleanup.RunAsync(db, retagBuiltFiles: true);
            Assert.Equal((0, 0, 0), (third.Songs, third.Plays, third.Skips));
        }

        await using var check = database.NewContext();
        var built = await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == building.Id);
        Assert.Equal(("Pop", LibraryBuildStatus.Pending), (built.Genre, built.LibraryBuildStatus));
        string?[] copies = ["Pop", null, "Hip Hop; Contemporary R&B", "Road Trip; Pop", "Pop", "Road Trip", "Road Trip; Pop"];
        // Ordered by content: EF may insert one batch in any order.
        Assert.Equal(copies.Order(), (await check.ListeningEvents.IgnoreQueryFilters().Select(e => e.Genre).ToListAsync()).Order());
        Assert.Equal(copies.Order(), (await check.SongSkips.IgnoreQueryFilters().Select(e => e.Genre).ToListAsync()).Order());
    }

    [Theory]
    [InlineData("hiphop")]
    [InlineData("Hip-Hop")]
    [InlineData("Forro\u0301")]
    public void A_genre_is_known_in_any_spelling(string label) => Assert.True(KnownGenres.Contains(label));

    private static SongMetadata Song(int n, string genre, string? answer) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/music/{n}.flac",
        FileName = $"{n}.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Genre = genre,
        LibraryBuildStatus = LibraryBuildStatus.Done,
        LibraryBuiltAtUtc = DateTime.UtcNow,
        DestinationPath = $"/library/{n}.flac",
        ProviderAttempts = answer is null ? [] :
        [
            new SongProviderAttempt
            {
                Provider = EnrichmentProvider.MusicBrainzWeb,
                Status = ProviderAttemptStatus.Matched,
                AttemptedAtUtc = DateTime.UtcNow,
                MatchedDataJson = JsonSerializer.Serialize(new { MatchWarnings = Array.Empty<string>(), Genre = answer }),
            },
        ],
    };

    private sealed class FixedOptions(MusicEnricherOptions value) : IOptionsMonitor<MusicEnricherOptions>
    {
        public MusicEnricherOptions CurrentValue => value;
        public MusicEnricherOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MusicEnricherOptions, string?> listener) => null;
    }
}
