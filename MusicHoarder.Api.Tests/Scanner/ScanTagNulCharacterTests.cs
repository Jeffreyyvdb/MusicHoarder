using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Scanner;

public class ScanTagNulCharacterTests : IDisposable
{
    private readonly string tempDir =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mh-nultag-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public async Task Index_CompletesAndSavesBothFiles_WhenOneTagContainsNul()
    {
        Seed("silence.flac", "tagged", "Al\0bum");
        Seed("silence.flac", "healthy", "Album");

        await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(new RejectsNulLikePostgres())
            .Options);
        var index = new IndexService(
            Scanner(), db, new ScanProgressTracker(), new TestOwnerLookupService(),
            new CoverArtResolver(new FileSystem(), new NoPictures()),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/source", DestinationDirectory = "/dest", ScanSettleSeconds = 0,
            }),
            new MusicVideoChannel(), NullLogger<IndexService>.Instance);

        await index.IndexAsync(Guid.NewGuid(), tempDir);
        db.ChangeTracker.Clear();
        await index.IndexAsync(Guid.NewGuid(), tempDir);
        db.ChangeTracker.Clear();

        var rows = await db.Songs.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Album", rows.Single(s => s.FileName == "tagged.flac").Album);
        Assert.Contains(rows, s => s.FileName == "healthy.flac");
    }

    private string Seed(string fixture, string name, string album)
    {
        var path = Path.Combine(tempDir, name + Path.GetExtension(fixture));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), path);
        using var file = TagLib.File.Create(path);
        file.Tag.Album = album;
        file.Tag.Title = name;
        file.Tag.Performers = ["Artist"];
        file.Save();
        return path;
    }

    private static FileScanner Scanner() =>
        new(new FileSystem(), new NoFingerprint(), NullLogger<FileScanner>.Instance);

    public void Dispose() => Directory.Delete(tempDir, recursive: true);

    /// <summary>Stands in for the server's error 22021 (invalid byte sequence for encoding "UTF8": 0x00).</summary>
    private sealed class RejectsNulLikePostgres : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries()
                         .Where(e => e.State is EntityState.Added or EntityState.Modified))
                foreach (var property in entry.Properties)
                    if (property.CurrentValue is string text && text.Contains('\0'))
                        throw new DbUpdateException($"PostgreSQL text cannot contain NUL in {property.Metadata.Name}");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class NoPictures : IEmbeddedPictureReader
    {
        public EmbeddedPicture? ReadFront(string filePath) => null;
    }

    private sealed class NoFingerprint : IFpcalcService
    {
        public Task<FpcalcOutcome> GetFingerprintAsync(string filePath, int? maxLengthSeconds = null, CancellationToken ct = default) =>
            Task.FromResult(FpcalcOutcome.Failure("test"));
    }
}
