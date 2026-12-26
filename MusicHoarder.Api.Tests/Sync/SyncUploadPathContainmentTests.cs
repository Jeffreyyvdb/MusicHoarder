using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Tests.Sync;

/// <summary>A sync peer's Extension / album artist must never place or delete files outside the managed directory.</summary>
public class SyncUploadPathContainmentTests : IDisposable
{
    private readonly string baseDir = Path.Combine(Path.GetTempPath(), $"mh-sync-upload-{Guid.NewGuid():N}");
    private string SyncedDir => Path.Combine(baseDir, "lib", "synced");

    public SyncUploadPathContainmentTests() => Directory.CreateDirectory(SyncedDir);

    public void Dispose()
    {
        try { Directory.Delete(baseDir, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("/../../../planted")]
    [InlineData(".flac/../../../planted")]
    [InlineData("/../../../../planted")]
    [InlineData(".exe")]
    public async Task ExtensionThatIsNotAnAudioSuffix_IsRejectedAndWritesNothingOutside(string extension)
    {
        await using var db = NewContext();
        var service = CreateService(db);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.IngestAsync(Payload(extension, "ArtA"), Bytes(), default));

        Assert.Empty(await db.Songs.ToListAsync());
        Assert.Empty(OutsideManaged());
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    public async Task DotOnlyArtistFolder_StaysInsideManagedDirectory(string artist)
    {
        await using var db = NewContext();
        var service = CreateService(db);

        await service.IngestAsync(Payload(".flac", artist), Bytes(), default);

        var song = await db.Songs.SingleAsync();
        var root = Path.GetFullPath(SyncedDir) + Path.DirectorySeparatorChar;
        Assert.StartsWith(root, Path.GetFullPath(song.SourcePath), StringComparison.Ordinal);
        Assert.Empty(OutsideManaged());
    }

    // Anything under baseDir that is not inside the managed directory.
    private List<string> OutsideManaged() =>
        Directory.EnumerateFileSystemEntries(baseDir, "*", SearchOption.AllDirectories)
            .Where(p => !p.StartsWith(Path.GetFullPath(SyncedDir), StringComparison.Ordinal)
                && !p.Equals(Path.Combine(baseDir, "lib"), StringComparison.Ordinal)
                && !p.EndsWith("victim.cfg", StringComparison.Ordinal))
            .ToList();

    private static MemoryStream Bytes() => new(Enumerable.Repeat((byte)7, 32).ToArray());

    private static SyncTrackPayload Payload(string extension, string albumArtist)
        => SyncIngestServicePropertyTests.Upload(extension, albumArtist, "x");

    private SyncIngestService CreateService(MusicHoarderDbContext db)
        => SyncIngestServicePropertyTests.Service(db, SyncedDir);
}
