using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Listening;

public sealed class SkipPostgresTests
{
    private static CurrentUser Admin => new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");

    [PostgresFact]
    public async Task A_copy_of_the_batch_saved_in_between_is_counted_once()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;
        await using (var seed = database.NewContext())
        {
            var song = new SongMetadata
            {
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/music/one.mp3",
                FileName = "one.mp3",
                Extension = ".mp3",
                FileSizeBytes = 1,
                Artist = "Daft Punk",
                Title = "One More Time",
                DurationSeconds = 320,
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
            };
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            songId = song.Id;
        }

        var raced = new SkipReport(Guid.NewGuid(), songId, DateTime.UtcNow.AddMinutes(-1), 10, "app");
        var other = new SkipReport(Guid.NewGuid(), songId, DateTime.UtcNow.AddMinutes(-1), 20, "system");

        var copy = new CopySavedFirst(async () =>
        {
            await using var rival = database.NewContextFor(Admin);
            await SkipRecorder.RecordAsync(
                rival, await TestLibraryScope.For(Admin).ResolveAsync(rival, CancellationToken.None),
                TestUsers.OwnerId, [raced], DateTime.UtcNow, CancellationToken.None);
        });
        await using (var db = database.NewContextFor(Admin, copy))
        {
            var scope = await TestLibraryScope.For(Admin).ResolveAsync(db, CancellationToken.None);
            var recorded = await SkipRecorder.RecordAsync(
                db, scope, TestUsers.OwnerId, [raced, other], DateTime.UtcNow, CancellationToken.None);
            Assert.Equal(1, recorded);
        }

        await using var verify = database.NewContext();
        var stored = await verify.SongSkips.IgnoreQueryFilters().OrderBy(s => s.PositionSeconds).ToListAsync();
        Assert.Equal([raced.Id, other.Id], stored.Select(s => s.ClientId));
    }

    /// <summary>Saves a rival copy of the batch just before the first save, as a concurrent retry would.</summary>
    private sealed class CopySavedFirst(Func<Task> rival) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await rival();
            }
            return result;
        }
    }
}
