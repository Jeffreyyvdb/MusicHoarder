using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Playlists;

/// <summary>
/// Persists custom playlist cover images on disk under a dedicated writable directory.
/// </summary>
public interface IPlaylistCoverStore
{
    /// <summary>
    /// Atomically writes <paramref name="bytes"/> for <paramref name="playlistId"/> using the canonical
    /// extension for <paramref name="contentType"/>, returning the saved file path.
    /// </summary>
    Task<string> SaveAsync(int playlistId, byte[] bytes, string contentType, CancellationToken ct);

    /// <summary>
    /// Best-effort deletion of a stored playlist cover file. Missing files are ignored.
    /// </summary>
    Task DeleteAsync(string? path, CancellationToken ct);

    /// <summary>Whether the stored cover file exists on disk.</summary>
    bool Exists(string? path);
}

public sealed class PlaylistCoverStore(string rootDirectory, ILogger<PlaylistCoverStore> logger) : IPlaylistCoverStore
{
    private readonly string _rootDirectory = rootDirectory;

    public async Task<string> SaveAsync(int playlistId, byte[] bytes, string contentType, CancellationToken ct)
    {
        Directory.CreateDirectory(_rootDirectory);
        var ext = CoverArtResolver.ExtensionForContentType(contentType);
        var targetPath = Path.Combine(_rootDirectory, $"playlist-{playlistId}{ext}");
        var tempPath = Path.Combine(_rootDirectory, $".playlist-{playlistId}-{Guid.NewGuid():N}{ext}.tmp");

        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, ct);
            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public Task DeleteAsync(string? path, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(path))
            TryDeleteFile(path);
        return Task.CompletedTask;
    }

    public bool Exists(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove playlist cover file {Path}", path);
        }
    }
}
