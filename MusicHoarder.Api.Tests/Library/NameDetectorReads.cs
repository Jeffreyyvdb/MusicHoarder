using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>Runs one name detector on its own read of the library, as <see cref="InboxNameDetector"/> does for all three.</summary>
internal static class NameDetectorReads
{
    public static async Task<ArtistDuplicateReport> DetectAsync(
        this ArtistDuplicateService service, MusicHoarderDbContext db, Guid ownerUserId) =>
        await service.DetectInLibraryAsync(ownerUserId, await ReadAsync(db, ArtistDuplicateService.SharedReadColumns));

    public static async Task<IReadOnlyList<AlbumDuplicatePair>> DetectAsync(
        this AlbumDuplicateDetector detector, MusicHoarderDbContext db, Guid ownerUserId) =>
        await detector.DetectInLibraryAsync(ownerUserId, await ReadAsync(db, AlbumDuplicateDetector.SharedReadColumns));

    public static async Task<IReadOnlyList<AlbumSplitGroup>> DetectAsync(this IAlbumSplitHealer healer, MusicHoarderDbContext db) =>
        await healer.DetectInLibraryAsync(await ReadAsync(db, AlbumSplitHealer.SharedReadColumns));

    private static Task<List<SongMetadata>> ReadAsync(MusicHoarderDbContext db, SongColumnSet columns) =>
        db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            .ExcludingDemoTenant()
            .OrderBy(s => s.Id)
            .WithOnly(db, columns)
            .ToListAsync();
}
