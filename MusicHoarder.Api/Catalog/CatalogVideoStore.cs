using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Common;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Catalog;

public interface ICatalogVideoStore
{
    Task<CatalogVideo?> FindAsync(string deezerId, CancellationToken ct);

    Task SaveAsync(string deezerId, CatalogVideo video, CancellationToken ct);
}

/// <summary>
/// <see cref="CatalogTrackVideo"/> rows. They only save a search, so a database error costs that search
/// and never the song.
/// </summary>
public sealed class CatalogVideoStore(
    IServiceScopeFactory scopes, TimeProvider time, ILogger<CatalogVideoStore> logger) : ICatalogVideoStore
{
    public async Task<CatalogVideo?> FindAsync(string deezerId, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            return await db.CatalogTrackVideos.AsNoTracking()
                .Where(v => v.DeezerTrackId == deezerId)
                .Select(v => new CatalogVideo(v.YouTubeVideoId, v.VideoTitle, v.DurationMs))
                .FirstOrDefaultAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the stored video of catalog track {DeezerId}", LogSanitizer.ForLog(deezerId));
            return null;
        }
    }

    public async Task SaveAsync(string deezerId, CatalogVideo video, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var title = video.Title.Truncate(512) ?? "";
            var row = await db.CatalogTrackVideos.FirstOrDefaultAsync(v => v.DeezerTrackId == deezerId, ct);
            if (row is null)
            {
                row = new CatalogTrackVideo { DeezerTrackId = deezerId, YouTubeVideoId = video.Id, VideoTitle = title };
                db.CatalogTrackVideos.Add(row);
            }
            row.YouTubeVideoId = video.Id;
            row.VideoTitle = title;
            row.DurationMs = video.DurationMs;
            row.ChosenAtUtc = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not store the video of catalog track {DeezerId}", LogSanitizer.ForLog(deezerId));
        }
    }
}
