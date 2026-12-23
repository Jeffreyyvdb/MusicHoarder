using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Gives the account that asked for a download its own song row for the stored file. The library
/// owner's downloads become rows through the scan; the scan only ever writes the library owner's rows,
/// so for anyone else the download worker writes the row itself, built the way the scan builds one.
/// </summary>
public sealed class DownloadedSongRows(IFileScanner fileScanner, ICoverArtResolver coverArtResolver)
{
    /// <summary>
    /// Reads a finished download's tags while it is still in staging: once stored, the file sits under a
    /// hidden name until its item is saved. Null when it cannot be read.
    /// </summary>
    public Task<SongMetadata?> ReadAsync(string stagedPath, CancellationToken ct) =>
        fileScanner.ScanFileAsync(stagedPath, tagsOnly: true, ct);

    /// <summary>
    /// Returns <paramref name="ownerId"/>'s live row at <paramref name="path"/>, from what
    /// <see cref="ReadAsync"/> read before the file was stored there: the row they have, their
    /// soft-deleted one brought back, or a new one added to the context. Two requests can end at one
    /// stored file, and a library holds one row per path. An existing row takes the download's
    /// <see cref="SongMetadata.IndexedAtUtc"/>, which is what the daily download quota counts
    /// (<see cref="Wishlist.MemberQuotas.DownloadsTodayAsync"/>). With <paramref name="reusedStoredFile"/>
    /// nothing was downloaded: a new row is marked so, and an existing one keeps the download it already
    /// counted as. Does not save; call it under
    /// <see cref="Assets.AudioAssetRegistry.ClaimAsync"/> and save before letting go.
    /// </summary>
    public async Task<SongMetadata> EnsureAsync(
        MusicHoarderDbContext db, Guid ownerId, string path, SongMetadata read, CancellationToken ct,
        bool reusedStoredFile = false)
    {
        var existing = db.Songs.Local.FirstOrDefault(s => s.OwnerUserId == ownerId && s.SourcePath == path)
            ?? await db.Songs
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId && s.SourcePath == path, ct);
        return EnsurePrepared(db, ownerId, path, read, existing, reusedStoredFile);
    }

    /// <summary>
    /// Resolves <paramref name="ownerId"/>'s live row at <paramref name="path"/> against an already-loaded
    /// <paramref name="existing"/> row (active, soft-deleted, or null) without querying the database.
    /// Applies the exact same revival and creation rules as <see cref="EnsureAsync"/>.
    /// </summary>
    public SongMetadata EnsurePrepared(
        MusicHoarderDbContext db, Guid ownerId, string path, SongMetadata read, SongMetadata? existing,
        bool reusedStoredFile = false)
    {
        if (existing is not null)
        {
            existing.FileSizeBytes = read.FileSizeBytes;
            existing.LastModifiedUtc = read.LastModifiedUtc;
            if (!reusedStoredFile)
            {
                existing.IndexedAtUtc = read.IndexedAtUtc;
                existing.ReusedStoredFile = false;
            }
            if (existing.DeletedAtUtc is null)
                return existing;

            existing.DeletedAtUtc = null;
            // Asked for again, it is fingerprinted and built again, as the scan does for a file it finds
            // back at a removed song's path; a build quarantined after failing would otherwise never run.
            existing.ClearFingerprintFailure();
            if (existing.LibraryBuildStatus == LibraryBuildStatus.Failed)
                existing.ResetLibraryBuild();
            return existing;
        }

        read.OwnerUserId = ownerId;
        read.SourcePath = path;
        read.ReusedStoredFile = reusedStoredFile;
        read.FileName = Path.GetFileName(path);
        read.Extension = Path.GetExtension(path).ToLowerInvariant();
        if (!read.HasCoverArt)
            read.HasCoverArt = coverArtResolver.DirectoryHasCoverImage(Path.GetDirectoryName(path));
        db.Songs.Add(read);
        return read;
    }
}
