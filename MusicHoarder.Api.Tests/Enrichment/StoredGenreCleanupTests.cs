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

        var mixed = Song(1, Junk);
        var onlyJunk = Song(2, "Offizielle Charts");
        var clean = Song(3, "Hip Hop; Contemporary R&B");
        // Edited by hand: "Road Trip" is the user's, the chart tag was already there from MusicBrainz.
        var edited = Song(4, "Road Trip; Offizielle Charts; Pop");
        edited.LockManualApproval();
        edited.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.MusicBrainzWeb,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = """{"MatchWarnings":[],"Genre":"Offizielle Charts; Pop"}""",
        });

        await using (var db = database.NewContext())
        {
            db.Songs.AddRange(mixed, onlyJunk, clean, edited);
            await db.SaveChangesAsync();
            const int gone = 999_999;
            foreach (var (id, genre) in new[]
                { (mixed.Id, Junk), (onlyJunk.Id, "Offizielle Charts"), (clean.Id, clean.Genre!), (edited.Id, edited.Genre!), (gone, Junk) })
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

            var second = await StoredGenreCleanup.RunAsync(db, retagBuiltFiles: true);
            Assert.Equal((0, 0, 0), (second.Songs, second.Plays, second.Skips));
        }

        await using var check = database.NewContext();
        var songs = await check.Songs.IgnoreQueryFilters().OrderBy(s => s.SourcePath).ToListAsync();
        Assert.Equal(["Pop", null, "Hip Hop; Contemporary R&B", "Road Trip; Pop"], songs.Select(s => s.Genre));
        // Re-tagged in place: still in the library, with the date it was added.
        Assert.Equal(
            [LibraryBuildStatus.Pending, LibraryBuildStatus.Pending, LibraryBuildStatus.Done, LibraryBuildStatus.Pending],
            songs.Select(s => s.LibraryBuildStatus));
        Assert.All(songs, s => Assert.NotNull(s.DestinationPath));
        Assert.All(songs, s => Assert.NotNull(s.LibraryBuiltAtUtc));

        string?[] copies = ["Pop", null, "Hip Hop; Contemporary R&B", "Road Trip; Pop", "Pop"];
        Assert.Equal(copies, await check.ListeningEvents.IgnoreQueryFilters().OrderBy(e => e.Id).Select(e => e.Genre).ToListAsync());
        Assert.Equal(copies, await check.SongSkips.IgnoreQueryFilters().OrderBy(e => e.Id).Select(e => e.Genre).ToListAsync());
    }

    private static SongMetadata Song(int n, string genre) => new()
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
    };

    private sealed class FixedOptions(MusicEnricherOptions value) : IOptionsMonitor<MusicEnricherOptions>
    {
        public MusicEnricherOptions CurrentValue => value;
        public MusicEnricherOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MusicEnricherOptions, string?> listener) => null;
    }
}
