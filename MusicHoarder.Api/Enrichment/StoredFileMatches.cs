using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Enrichment;

/// <summary>What one provider answered for a song's stored file, asked for another song on the same file.</summary>
internal sealed record StoredFileMatch(EnrichmentProvider Provider, ProviderAttemptStatus Status, string? MatchedDataJson);

/// <summary>
/// In hosted storage several accounts' songs can play one stored file. A provider's answer depends on the
/// file and on the names it arrived with, so a second song with the same file and the same names gets the
/// answers the first one got, and nothing is asked again.
/// <para>
/// Only answers are copied (<see cref="SongProviderAttempt"/>), never the other song's fields. The consensus
/// then runs for this song on its own, so another account's edits, approvals and aliases stay theirs.
/// </para>
/// </summary>
internal static class StoredFileMatches
{
    // Songs on one file are enriched one after another, so two that arrive together ask once. Striped by
    // file; two files sharing a stripe only wait for each other.
    private static readonly SemaphoreSlim[] Gates = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    public static async Task<IDisposable> LockFileAsync(MusicHoarderDbContext db, SongMetadata song, CancellationToken ct)
    {
        var file = await StoragePathAsync(db, song, ct) ?? song.SourcePath;
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(file) % Gates.Length];
        await gate.WaitAsync(ct);
        return new Gate(gate);
    }

    /// <summary>
    /// The answers of <paramref name="providers"/> known for <paramref name="song"/>'s file: a match before a
    /// "no match" that is not due for a retry. Rate limits and failures are never taken over.
    /// </summary>
    public static async Task<IReadOnlyList<StoredFileMatch>> FindAsync(
        MusicHoarderDbContext db, SongMetadata song, IReadOnlyCollection<EnrichmentProvider> providers, DateTime now, CancellationToken ct)
    {
        if (providers.Count == 0 || song.IsSynthetic || song.OwnerUserId == WellKnownUsers.DemoId)
            return [];

        var assetId = song.AudioAssetId;
        List<string> paths = await StoragePathAsync(db, song, ct) is { } stored ? [song.SourcePath, stored] : [song.SourcePath];
        var others = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ExcludingDemoTenant()
            .Where(s => s.Id != song.Id && s.DeletedAtUtc == null && !s.IsSynthetic
                && ((assetId != null && s.AudioAssetId == assetId)
                    || (s.SourceReleasedAtUtc == null && paths.Contains(s.SourcePath))))
            .Select(s => new
            {
                Title = s.OriginalMetadataCaptured ? s.OriginalTitle : s.Title,
                Artist = s.OriginalMetadataCaptured ? s.OriginalArtist : s.Artist,
                Album = s.OriginalMetadataCaptured ? s.OriginalAlbum : s.Album,
                Attempts = s.ProviderAttempts
                    .Where(a => providers.Contains(a.Provider)
                        && ((a.Status == ProviderAttemptStatus.Matched && a.MatchedDataJson != null)
                            || (a.Status == ProviderAttemptStatus.NoMatch && a.NextRetryAfterUtc > now)))
                    .Select(a => new StoredFileMatch(a.Provider, a.Status, a.MatchedDataJson))
                    .ToList(),
            })
            .ToListAsync(ct);

        var names = song.OriginalMetadataCaptured
            ? Names(song.OriginalTitle, song.OriginalArtist, song.OriginalAlbum)
            : Names(song.Title, song.Artist, song.Album);
        return [.. others
            .Where(o => names.Title.Length > 0 && Names(o.Title, o.Artist, o.Album) == names)
            .SelectMany(o => o.Attempts)
            .OrderBy(a => a.Status)
            .DistinctBy(a => a.Provider)];
    }

    private static async Task<string?> StoragePathAsync(MusicHoarderDbContext db, SongMetadata song, CancellationToken ct) =>
        song.AudioAssetId is { } id
            ? await db.AudioAssets.Where(a => a.Id == id).Select(a => a.StoragePath).FirstOrDefaultAsync(ct)
            : null;

    private static (string Title, string Parts, string Artist, string Album) Names(string? title, string? artist, string? album) =>
        (SpotifyTrackLibraryMatcher.VersionedTitle(title),
            SpotifyTrackLibraryMatcher.PartNumbers(title),
            TitleNormalizer.NormalizeArtistKey(ArtistCreditNormalizer.GetPrimaryArtist(artist)),
            TitleNormalizer.NormalizeArtistKey(album));

    private sealed class Gate(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
