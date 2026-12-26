using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Assets;

/// <summary>What reading a file once tells us: its SHA-256 and what the tag reader says about its audio.</summary>
public sealed record AudioFileFacts(
    string Path,
    string Sha256,
    long SizeBytes,
    string Container,
    string? Codec,
    int? Bitrate,
    int? SampleRate,
    int? DurationMs,
    DateTime LastWriteUtc);

/// <summary>
/// Registers audio files as <see cref="AudioAsset"/>s and links songs to them. Two ways in:
/// <list type="bullet">
/// <item>A file that already exists is registered where it is (<see cref="LinkAsync"/>): the hosted build
/// and the adoption job read it and never move or change it.</item>
/// <item>A hosted download is parked in the content store (<see cref="StoreDownloadAsync"/>) and published
/// once its item is saved, unless the same bytes are already stored, in which case the staged copy is
/// dropped.</item>
/// </list>
/// Reading a file (<see cref="ReadAsync"/>) touches only the disk, so callers can do it in parallel and
/// keep the database work on one context.
/// </summary>
public sealed class AudioAssetRegistry(
    IOptionsMonitor<MusicEnricherOptions> options,
    TimeProvider time,
    ILogger<AudioAssetRegistry> logger)
{
    private const int ReadBufferSize = 1024 * 1024;
    private static readonly SemaphoreSlim Claims = new(1, 1);
    private static readonly AsyncLocal<int> ClaimDepth = new();
    private static readonly Lock RestampLock = new();
    private static readonly Dictionary<string, int> ReservedRestampPaths = new(StringComparer.Ordinal);
    private static readonly Lock DeleteLock = new();
    private static readonly Dictionary<string, DeleteReservationEntry> ReservedDeletePaths = new(StringComparer.Ordinal);

    /// <summary>
    /// Held by anything that links songs to assets and saves, or deletes a file an asset could store:
    /// the hosted build, the adoption job, hosted downloads, the staged-source release, upgrade merges
    /// and report removals. Two linkers then never insert the same hash, and a release never deletes a
    /// file adoption is linking. The API runs as one process, so an in-process lock covers every writer.
    /// Not re-entrant: take it once, around the read-check-save of one unit of work.
    /// </summary>
    public static async Task<IDisposable> ClaimAsync(CancellationToken ct)
    {
        await Claims.WaitAsync(ct);
        ClaimDepth.Value++;
        return new Claim();
    }

    /// <summary>
    /// Reserves <paramref name="paths"/> while an in-flight restamp rewrites tags or embeds artwork
    /// outside <see cref="ClaimAsync"/>. Acquire the reservation while holding <see cref="ClaimAsync"/>
    /// after verifying no active <see cref="AudioAsset"/> exists for those paths; linkers check
    /// <see cref="IsRestampReserved"/> and skip reserved paths until the reservation is disposed.
    /// </summary>
    public static IDisposable ReserveRestampPaths(IEnumerable<string> paths)
    {
        var normalized = paths
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(NormalizePath)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (normalized.Length == 0)
            return EmptyDisposable.Instance;

        lock (RestampLock)
        {
            foreach (var path in normalized)
                ReservedRestampPaths[path] = ReservedRestampPaths.GetValueOrDefault(path) + 1;
        }
        return new RestampReservation(normalized);
    }

    /// <summary>True when a restamp is currently rewriting tags or embedding artwork at <paramref name="path"/>.</summary>
    public static bool IsRestampReserved(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var normalized = NormalizePath(path);
        lock (RestampLock)
            return ReservedRestampPaths.ContainsKey(normalized);
    }

    /// <summary>
    /// Reserves <paramref name="paths"/> while an in-flight unused-file deletion unlinks them outside
    /// <see cref="ClaimAsync"/> and finalizes their purge marks. Acquire the reservation while holding
    /// <see cref="ClaimAsync"/> after committing the initial purge marks, and dispose it only after the
    /// finalize commit completes. Linkers skip reserved paths (<see cref="IsDeleteReserved"/>) and
    /// download storage paths wait for reservations to clear (<see cref="WaitForDeleteReservationAsync"/>)
    /// outside <see cref="ClaimAsync"/> so an in-flight delete never removes a newly stored file.
    /// </summary>
    public static IDisposable ReserveDeletePaths(IEnumerable<string> paths)
    {
        var normalized = paths
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(NormalizePath)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (normalized.Length == 0)
            return EmptyDisposable.Instance;

        lock (DeleteLock)
        {
            foreach (var path in normalized)
            {
                if (ReservedDeletePaths.TryGetValue(path, out var entry))
                    entry.Count++;
                else
                    ReservedDeletePaths[path] = new DeleteReservationEntry { Count = 1 };
            }
        }
        return new DeleteReservation(normalized);
    }

    /// <summary>True when an unused-file deletion is currently unlinking or finalizing <paramref name="path"/>.</summary>
    public static bool IsDeleteReserved(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var normalized = NormalizePath(path);
        lock (DeleteLock)
            return ReservedDeletePaths.ContainsKey(normalized);
    }

    /// <summary>
    /// Waits until any active deletion reservation on <paramref name="path"/> is released.
    /// Must be called outside <see cref="ClaimAsync"/> because the deletion's finalize step acquires
    /// <see cref="ClaimAsync"/> before releasing its reservation.
    /// </summary>
    public static async Task WaitForDeleteReservationAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
            return;
        var normalized = NormalizePath(path);
        while (true)
        {
            Task? waitTask;
            lock (DeleteLock)
                waitTask = ReservedDeletePaths.TryGetValue(normalized, out var entry) ? entry.Released.Task : null;
            if (waitTask is null)
                return;
            await waitTask.WaitAsync(ct);
        }
    }

    /// <summary>
    /// Waits until all active deletion reservations on <paramref name="paths"/> are released.
    /// Must be called outside <see cref="ClaimAsync"/>.
    /// </summary>
    public static async Task WaitForDeleteReservationsAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        foreach (var path in paths.Where(p => !string.IsNullOrEmpty(p)).Select(NormalizePath).Distinct(StringComparer.Ordinal))
            await WaitForDeleteReservationAsync(path, ct);
    }

    private sealed class DeleteReservationEntry
    {
        public int Count;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DeleteReservation(string[] paths) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            List<TaskCompletionSource>? toSignal = null;
            lock (DeleteLock)
            {
                foreach (var path in paths)
                {
                    if (!ReservedDeletePaths.TryGetValue(path, out var entry))
                        continue;
                    if (entry.Count <= 1)
                    {
                        ReservedDeletePaths.Remove(path);
                        (toSignal ??= []).Add(entry.Released);
                    }
                    else
                    {
                        entry.Count--;
                    }
                }
            }

            if (toSignal is not null)
            {
                foreach (var tcs in toSignal)
                    tcs.TrySetResult();
            }
        }
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class RestampReservation(string[] paths) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            lock (RestampLock)
            {
                foreach (var path in paths)
                {
                    if (!ReservedRestampPaths.TryGetValue(path, out var count))
                        continue;
                    if (count <= 1)
                        ReservedRestampPaths.Remove(path);
                    else
                        ReservedRestampPaths[path] = count - 1;
                }
            }
        }
    }

    private sealed class Claim : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                ClaimDepth.Value = Math.Max(0, ClaimDepth.Value - 1);
                Claims.Release();
            }
        }
    }

    /// <summary>Hashes and probes a file. Null when it does not exist.</summary>
    public async Task<AudioFileFacts?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        var lastWrite = File.GetLastWriteTimeUtc(path);
        var (sha, size) = await HashAsync(path, ct);
        var (codec, bitrate, sampleRate, durationMs) = Probe(path);
        return new AudioFileFacts(
            NormalizePath(path), sha, size, ContainerOf(path), codec, bitrate, sampleRate, durationMs, lastWrite);
    }

    /// <summary>The lowercase hex SHA-256 of a file's bytes, and its size when it was opened.</summary>
    public static async Task<(string Sha256, long SizeBytes)> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var size = stream.Length;
        return (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)), size);
    }

    /// <summary>
    /// Whether <paramref name="facts"/> were read from the file <paramref name="song"/> was indexed from: the
    /// same size and modification time, to the microsecond Postgres keeps. Linkers leave a file that changed
    /// since for the scanner to re-index first, so an asset's hash always describes the bytes its songs were
    /// indexed from. The scanner relies on that to tell a touched file from a changed one.
    /// </summary>
    public static bool IsIndexedFile(AudioFileFacts facts, SongMetadata song)
        => facts.SizeBytes == song.FileSizeBytes
           && Math.Abs((facts.LastWriteUtc - song.LastModifiedUtc).Ticks) < TimeSpan.TicksPerMicrosecond;

    /// <summary>
    /// Whether the file is still the one <see cref="ReadAsync"/> hashed: there, with the same size and
    /// modification time. Linkers check it under <see cref="ClaimAsync"/>, after hashing outside it.
    /// </summary>
    public static bool Unchanged(AudioFileFacts facts)
    {
        var file = new FileInfo(facts.Path);
        return file.Exists && file.Length == facts.SizeBytes && file.LastWriteTimeUtc == facts.LastWriteUtc;
    }

    /// <summary>
    /// The SHA-256 a content-store file is named by, without reading it: a stored file is never
    /// written to, so its name stays its hash. Null for a path outside the store.
    /// </summary>
    public string? ContentStoreSha(string path)
    {
        var store = options.CurrentValue.ResolvedContentStoreDirectory;
        if (string.IsNullOrWhiteSpace(store))
            return null;
        var normalized = NormalizePath(path);
        if (!normalized.StartsWith(IndexService.NormalizeRootPrefix(store), StringComparison.Ordinal))
            return null;
        var stem = System.IO.Path.GetFileNameWithoutExtension(normalized);
        return stem.Length == 64 && stem.All(Uri.IsHexDigit) ? stem.ToLowerInvariant() : null;
    }

    /// <summary>The asset already holding these bytes, including one added to this context but not yet saved.</summary>
    public static async Task<AudioAsset?> FindAsync(MusicHoarderDbContext db, string sha256, CancellationToken ct)
        => db.AudioAssets.Local.FirstOrDefault(a => a.Sha256 == sha256)
            ?? await db.AudioAssets.FirstOrDefaultAsync(a => a.Sha256 == sha256, ct);

    /// <summary>
    /// Batch-loads assets for <paramref name="sha256s"/> in a single database query, preferring any
    /// instances already tracked in <paramref name="db"/>'s local view.
    /// </summary>
    public static async Task<Dictionary<string, AudioAsset>> FindManyAsync(
        MusicHoarderDbContext db, IEnumerable<string> sha256s, CancellationToken ct)
    {
        var result = new Dictionary<string, AudioAsset>(StringComparer.Ordinal);
        var missing = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sha in sha256s)
        {
            if (string.IsNullOrEmpty(sha) || result.ContainsKey(sha))
                continue;
            var local = db.AudioAssets.Local.FirstOrDefault(a => a.Sha256 == sha);
            if (local is not null)
                result[sha] = local;
            else
                missing.Add(sha);
        }

        if (missing.Count > 0)
        {
            var found = await db.AudioAssets
                .Where(a => missing.Contains(a.Sha256))
                .ToListAsync(ct);
            foreach (var asset in found)
                result[asset.Sha256] = asset;
        }

        return result;
    }

    /// <summary>
    /// Points <paramref name="song"/> at the asset for <paramref name="facts"/>, registering the file
    /// where it is when no asset has these bytes yet. Does not save; call it under <see cref="ClaimAsync"/>
    /// and save before letting go.
    /// </summary>
    public async Task<AudioAsset> LinkAsync(
        MusicHoarderDbContext db, SongMetadata song, AudioFileFacts facts, CancellationToken ct)
    {
        var asset = await FindAsync(db, facts.Sha256, ct);
        // A file registered in place may have changed since; the file being linked has these bytes now.
        if (asset is { PurgedAtUtc: null, Id: > 0 } && !await StillHoldsAsync(asset, ct) && Unchanged(facts))
            asset.StoragePath = facts.Path;
        asset ??= Add(db, facts, facts.Path);
        Link(song, asset, facts.Path);
        return asset;
    }

    /// <summary>
    /// Lock-safe counterpart to <see cref="LinkAsync"/> for batch callers: uses pre-loaded
    /// <paramref name="knownAssets"/> and pre-verified <paramref name="verifiedStorage"/> so zero
    /// per-song DB queries, SHA-256 hashes, or filesystem checks run while holding <see cref="ClaimAsync"/>.
    /// </summary>
    public AudioAsset LinkPrepared(
        MusicHoarderDbContext db,
        IDictionary<string, AudioAsset> knownAssets,
        IReadOnlyDictionary<string, bool> verifiedStorage,
        SongMetadata song,
        AudioFileFacts facts)
    {
        knownAssets.TryGetValue(facts.Sha256, out var asset);
        if (asset is { PurgedAtUtc: null, Id: > 0 })
        {
            // If verifiedStorage has a result for this asset's storage path, honor it without touching
            // disk under Claims. If a concurrent linker just inserted this asset between our pre-query
            // and ClaimAsync, treat its freshly-verified storage path as holding.
            if (verifiedStorage.TryGetValue(asset.StoragePath, out var holds) && !holds)
            {
                asset.StoragePath = facts.Path;
            }
        }
        else if (asset is null)
        {
            asset = Add(db, facts, facts.Path);
            knownAssets[facts.Sha256] = asset;
        }

        Link(song, asset, facts.Path, storageKnownPresent: true);
        return asset;
    }

    /// <summary>
    /// Points <paramref name="song"/> at an asset whose bytes are those of <paramref name="filePath"/>.
    /// A purged asset, or one whose file has gone, is stored at that file from now on. Does not save.
    /// </summary>
    public void Link(SongMetadata song, AudioAsset asset, string filePath)
        => Link(song, asset, filePath, storageKnownPresent: File.Exists(asset.StoragePath));

    /// <summary>
    /// Points <paramref name="song"/> at <paramref name="asset"/> using a pre-checked
    /// <paramref name="storageKnownPresent"/> flag so callers under <see cref="ClaimAsync"/> avoid
    /// synchronous disk I/O. Does not save.
    /// </summary>
    public void Link(SongMetadata song, AudioAsset asset, string filePath, bool storageKnownPresent)
    {
        if (asset.PurgedAtUtc is not null || !storageKnownPresent)
        {
            asset.PurgedAtUtc = null;
            asset.PurgeConfirmedAtUtc = null;
            asset.StoragePath = NormalizePath(filePath);
        }
        UnmarkLeft(asset, NormalizePath(filePath));
        song.AudioAsset = asset;
        if (asset.Id != 0)
            song.AudioAssetId = asset.Id;
        asset.LastReferencedAtUtc = time.GetUtcNow().UtcDateTime;
        if (asset.Fingerprint is null && !string.IsNullOrEmpty(song.Fingerprint))
            asset.Fingerprint = song.Fingerprint;
    }

    /// <summary>
    /// Records that a download uses the asset's file: updates <see cref="AudioAsset.LastReferencedAtUtc"/>, and
    /// lets the scanner index the file again. Does not touch the disk.
    /// </summary>
    public void TouchReferenced(AudioAsset asset)
    {
        asset.LastReferencedAtUtc = time.GetUtcNow().UtcDateTime;
        UnmarkLeft(asset, asset.StoragePath);
    }

    /// <summary>
    /// Records that a song left the file at <paramref name="path"/>, which stays on disk
    /// (<see cref="AudioAsset.LeftPaths"/>). Does not save.
    /// </summary>
    public static void MarkLeft(AudioAsset asset, string path, bool returnsOnPurge = false)
    {
        var left = NormalizePath(path);
        if (asset.LeftPaths?.Contains(left) != true)
            asset.LeftPaths = [.. asset.LeftPaths ?? [], left];
        if (returnsOnPurge && asset.OwnerLeftPaths?.Contains(left) != true)
            asset.OwnerLeftPaths = [.. asset.OwnerLeftPaths ?? [], left];
    }

    internal static void UnmarkLeft(AudioAsset asset, string path)
    {
        asset.LeftPaths = Without(asset.LeftPaths, path);
        asset.OwnerLeftPaths = Without(asset.OwnerLeftPaths, path);
    }

    /// <summary>
    /// The library owner starts over: the files their songs left for better copies may become songs again. Does
    /// not save; call it under <see cref="ClaimAsync"/> and save before letting go.
    /// </summary>
    public static async Task ReturnOwnerLeftFilesAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        foreach (var asset in await db.AudioAssets.Where(a => a.OwnerLeftPaths != null).ToListAsync(ct))
            foreach (var path in asset.OwnerLeftPaths!)
                UnmarkLeft(asset, path);
    }

    private static List<string>? Without(List<string>? paths, string path)
    {
        if (paths?.Contains(path) != true)
            return paths;
        return paths.Count == 1 ? null : [.. paths.Where(p => p != path)];
    }

    /// <summary>
    /// Registers or revives an <see cref="AudioAsset"/> pointing at <paramref name="storedPath"/> in
    /// the change tracker without touching disk or issuing DB queries. Callers park or verify files
    /// outside <see cref="ClaimAsync"/> and invoke this inside the short commit window.
    /// </summary>
    public AudioAsset RegisterStoredAsset(
        MusicHoarderDbContext db,
        IDictionary<string, AudioAsset> knownAssets,
        AudioFileFacts staged,
        string storedPath)
    {
        if (knownAssets.TryGetValue(staged.Sha256, out var existing))
        {
            existing.StoragePath = storedPath;
            existing.PurgedAtUtc = null;
            existing.PurgeConfirmedAtUtc = null;
            TouchReferenced(existing);
            return existing;
        }

        var added = Add(db, staged, storedPath);
        knownAssets[staged.Sha256] = added;
        return added;
    }

    /// <summary>
    /// Takes a finished download out of staging. When an asset with the same bytes exists and its file
    /// is still there, the staged copy is deleted and the existing file's path returned. Otherwise the
    /// file is parked beside <c>ab/cd/&lt;sha256&gt;.&lt;ext&gt;</c> in the content store
    /// (<see cref="DownloadPublication.Park"/>) and registered at that path; <c>Parked</c> tells the
    /// caller to publish it once the item is saved. The asset is added to the context but not saved.
    /// </summary>
    public async Task<(string Path, AudioAsset Asset, bool Parked)> StoreDownloadAsync(
        MusicHoarderDbContext db, AudioFileFacts staged, CancellationToken ct)
    {
        var storedPath = ContentPath(staged.Sha256, staged.Container);
        if (ClaimDepth.Value == 0)
            await WaitForDeleteReservationAsync(storedPath, ct);

        var existing = await FindAsync(db, staged.Sha256, ct);
        if (existing is { PurgedAtUtc: null } && !IsDeleteReserved(existing.StoragePath) && await StillHoldsAsync(existing, ct))
        {
            DeleteStaged(staged.Path);
            TouchReferenced(existing);
            return (existing.StoragePath, existing, false);
        }

        var parked = !File.Exists(storedPath) || IsDeleteReserved(storedPath);
        if (parked)
            // Always replace atomically through Park rather than reusing an existing .part file:
            // same hash means same bytes, and replacing guarantees a fresh mtime and avoids losing
            // the file if an abandonment sweep or concurrent publish removes the previous .part.
            DownloadPublication.Park(staged.Path, storedPath);
        else
            // Same name, so same bytes: already stored and published.
            DeleteStaged(staged.Path);

        if (existing is not null)
        {
            // Its file was purged or lost: the same bytes are back, now in the store.
            existing.StoragePath = storedPath;
            existing.PurgedAtUtc = null;
            existing.PurgeConfirmedAtUtc = null;
            TouchReferenced(existing);
            return (storedPath, existing, parked);
        }

        return (storedPath, Add(db, staged, storedPath), parked);
    }

    /// <summary>
    /// Before removing a song deletes its file: false when another live song, in any library, plays it,
    /// through an asset stored there, as its own source or library copy, or as the only copy left of a released download.
    /// Otherwise every asset stored at the path is
    /// marked purged, to be saved with the caller's other changes, and the caller may delete the file.
    /// </summary>
    public async Task<bool> TryPurgeForSongAsync(MusicHoarderDbContext db, string path, int songId, CancellationToken ct)
        => (await PurgeForSongsAsync(db, [path], new HashSet<int> { songId }, ct)).Count == 0;

    /// <summary>
    /// <see cref="TryPurgeForSongAsync"/> for many files at once: returns the <paramref name="paths"/> a
    /// live song outside <paramref name="songIds"/> plays, which must stay. Assets stored at the others are
    /// marked purged, to be saved with the caller's other changes.
    /// </summary>
    public async Task<HashSet<string>> PurgeForSongsAsync(
        MusicHoarderDbContext db, IReadOnlyCollection<string> paths, IReadOnlySet<int> songIds, CancellationToken ct)
    {
        var normalized = paths.Select(NormalizePath).Distinct(StringComparer.Ordinal).ToList();
        var assets = await db.AudioAssets
            .Where(a => a.PurgedAtUtc == null && normalized.Contains(a.StoragePath))
            .ToListAsync(ct);

        var assetIds = assets.Select(a => a.Id).ToList();
        // Songs keep the system's own slashes, which on Windows can be mixed within one path. Only paths from
        // there are compared by rewritten columns: no index covers those, and a rebuild asks this per song.
        var songs = db.Songs.IgnoreQueryFilters().Where(s => s.DeletedAtUtc == null);
        songs = normalized.Any(IsWindowsPath)
            ? songs.Where(s => normalized.Contains(s.SourcePath.Replace("\\", "/"))
                || (s.AudioAssetId != null && assetIds.Contains(s.AudioAssetId.Value))
                || normalized.Contains(s.DestinationPath!.Replace("\\", "/"))
                || (s.SourceReleasedAtUtc != null && normalized.Contains(s.PreviousDestinationPath!.Replace("\\", "/"))))
            : songs.Where(s => normalized.Contains(s.SourcePath)
                || (s.AudioAssetId != null && assetIds.Contains(s.AudioAssetId.Value))
                || normalized.Contains(s.DestinationPath!)
                || (s.SourceReleasedAtUtc != null && normalized.Contains(s.PreviousDestinationPath!)));
        var players = await songs
            .Select(s => new { s.Id, s.SourcePath, s.AudioAssetId, Copy = s.DestinationPath ?? (s.SourceReleasedAtUtc != null ? s.PreviousDestinationPath : null) })
            .ToListAsync(ct);
        players.RemoveAll(p => songIds.Contains(p.Id));

        var played = players.Select(p => NormalizePath(p.SourcePath)).ToHashSet(StringComparer.Ordinal);
        played.UnionWith(players.Select(p => p.Copy).OfType<string>().Select(NormalizePath));
        var playedAssets = players.Where(p => p.AudioAssetId != null).Select(p => p.AudioAssetId!.Value).ToHashSet();
        played.UnionWith(assets.Where(a => playedAssets.Contains(a.Id)).Select(a => a.StoragePath));

        var now = time.GetUtcNow().UtcDateTime;
        foreach (var asset in assets.Where(a => !played.Contains(a.StoragePath)))
        {
            asset.PurgedAtUtc = now;
            UnmarkLeft(asset, asset.StoragePath);
        }
        return paths.Where(p => played.Contains(NormalizePath(p))).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Verifies in parallel (outside <see cref="ClaimAsync"/>) whether each active asset's
    /// <see cref="AudioAsset.StoragePath"/> still holds its expected SHA-256 bytes.
    /// </summary>
    public async Task<Dictionary<string, bool>> VerifyStorageAsync(
        IEnumerable<(string StoragePath, string Sha256)> assets, int maxConcurrency, CancellationToken ct)
    {
        var distinct = assets
            .GroupBy(a => a.StoragePath, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        var verified = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        if (distinct.Count == 0)
            return new Dictionary<string, bool>(StringComparer.Ordinal);

        await Parallel.ForEachAsync(
            distinct,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxConcurrency), CancellationToken = ct },
            async (entry, token) =>
            {
                verified[entry.StoragePath] = await StillHoldsAsync(entry.StoragePath, entry.Sha256, token);
            });

        return new Dictionary<string, bool>(verified, StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="storagePath"/> still holds <paramref name="sha256"/>. A content-store
    /// file is never written to, so being there is enough; a file registered in place may have been
    /// changed since, so its bytes are hashed with <see cref="HashAsync"/> (without TagLib probing).
    /// </summary>
    public async Task<bool> StillHoldsAsync(string storagePath, string sha256, CancellationToken ct)
    {
        if (IsDeleteReserved(storagePath))
            return false;
        if (!File.Exists(storagePath))
            return false;
        if (ContentStoreSha(storagePath) == sha256)
            return true;
        try
        {
            var (actualSha, _) = await HashAsync(storagePath, ct);
            return string.Equals(actualSha, sha256, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the asset's file still has its bytes.
    /// </summary>
    private Task<bool> StillHoldsAsync(AudioAsset asset, CancellationToken ct)
        => StillHoldsAsync(asset.StoragePath, asset.Sha256, ct);

    /// <summary>Where the content store keeps a file with this hash.</summary>
    public string ContentPath(string sha256, string container)
    {
        var store = options.CurrentValue.ResolvedContentStoreDirectory;
        if (string.IsNullOrWhiteSpace(store))
            throw new InvalidOperationException("No content store is configured (MusicEnricher:ContentStoreDirectory or DownloadDirectory).");
        var name = string.IsNullOrEmpty(container) ? sha256 : $"{sha256}.{container}";
        return NormalizePath(System.IO.Path.Combine(store, sha256[..2], sha256[2..4], name));
    }

    private AudioAsset Add(MusicHoarderDbContext db, AudioFileFacts facts, string storagePath)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var asset = new AudioAsset
        {
            Sha256 = facts.Sha256,
            StoragePath = storagePath,
            SizeBytes = facts.SizeBytes,
            Container = facts.Container,
            Codec = facts.Codec.Truncate(128),
            Bitrate = facts.Bitrate,
            SampleRate = facts.SampleRate,
            DurationMs = facts.DurationMs,
            CreatedAtUtc = now,
            LastReferencedAtUtc = now,
        };
        db.AudioAssets.Add(asset);
        return asset;
    }

    private void DeleteStaged(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete staged download {Path}", LogSanitizer.ForLog(path));
        }
    }

    private (string? Codec, int? Bitrate, int? SampleRate, int? DurationMs) Probe(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            var properties = file.Properties;
            if (properties is null)
                return (null, null, null, null);
            var codec = properties.Codecs.OfType<TagLib.ICodec>().FirstOrDefault()?.Description;
            var duration = (int)properties.Duration.TotalMilliseconds;
            return (
                string.IsNullOrWhiteSpace(codec) ? null : codec,
                properties.AudioBitrate > 0 ? properties.AudioBitrate : null,
                properties.AudioSampleRate > 0 ? properties.AudioSampleRate : null,
                duration > 0 ? duration : null);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read audio properties of {Path}", LogSanitizer.ForLog(path));
            return (null, null, null, null);
        }
    }

    private static string ContainerOf(string path)
        => System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant() is { Length: > 0 and <= 16 } ext ? ext : "";

    internal static string NormalizePath(string path) => path.Replace('\\', '/');

    // A drive ("C:/") or a network share ("//server"), after NormalizePath.
    private static bool IsWindowsPath(string path) =>
        path.StartsWith("//", StringComparison.Ordinal) || (path.Length > 1 && path[1] == ':');
}
