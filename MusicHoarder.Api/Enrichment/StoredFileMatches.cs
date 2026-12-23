using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Enrichment.Providers;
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
/// An answer given after its owner edited or merged the song was asked with their names, and is not copied.
/// </para>
/// </summary>
internal static class StoredFileMatches
{
    // Longer than one song's lookups take, shorter than any retry time.
    private static readonly TimeSpan SamePass = TimeSpan.FromMinutes(10);

    private static readonly string[] CurationSources =
        [SongChangeAudit.ArtistMerge, SongChangeAudit.AlbumMerge, SongChangeAudit.ArtistCreditSplit];

    // Songs on one file are enriched one after another, so two that arrive together ask once. Striped by
    // file; two files sharing a stripe only wait for each other.
    private static readonly SemaphoreSlim[] Gates = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    public static async Task<FileLock> LockFileAsync(MusicHoarderDbContext db, SongMetadata song, CancellationToken ct)
    {
        var storedPath = await StoragePathAsync(db, song, ct);
        var file = storedPath ?? song.SourcePath;
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(file) % Gates.Length];
        await gate.WaitAsync(ct);
        return new FileLock(gate, storedPath);
    }

    /// <summary>
    /// The answers of <paramref name="providers"/> known for <paramref name="song"/>'s file: a match before a
    /// "no match" that is not due for a retry. Rate limits and failures are never taken over.
    /// </summary>
    public static async Task<IReadOnlyList<StoredFileMatch>> FindAsync(
        MusicHoarderDbContext db, SongMetadata song, IReadOnlyCollection<EnrichmentProvider> providers,
        string? storedPath, string? sourceRoot, DateTime now, CancellationToken ct)
    {
        if (providers.Count == 0 || song.IsSynthetic || song.OwnerUserId == WellKnownUsers.DemoId)
            return [];

        var assetId = song.AudioAssetId;
        List<string> paths = storedPath is not null && !string.Equals(storedPath, song.SourcePath, StringComparison.Ordinal)
            ? [song.SourcePath, storedPath]
            : [song.SourcePath];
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
                s.SourcePath,
                s.FileName,
                s.Extension,
                s.FileSizeBytes,
                s.LastModifiedUtc,
                s.IndexedAtUtc,
                Attempts = s.ProviderAttempts
                    .Where(a => !db.SongMetadataChanges.IgnoreQueryFilters().Any(c =>
                        c.SongId == s.Id && CurationSources.Contains(c.Source) && c.CreatedAtUtc <= a.AttemptedAtUtc))
                    .ToList(),
            })
            .ToListAsync(ct);

        var names = song.OriginalMetadataCaptured
            ? Names(song.OriginalTitle, song.OriginalArtist, song.OriginalAlbum)
            : Names(song.Title, song.Artist, song.Album);
        // Renamed since it arrived, it is to be looked up by its new names.
        if (Names(song.Title, song.Artist, song.Album) != names)
            return [];
        return [.. others
            .Where(o => names.Title.Length > 0 && Names(o.Title, o.Artist, o.Album) == names)
            .SelectMany(o => AskedWithArrivalNames(
                o.Attempts,
                new SongMetadata
                {
                    SourcePath = o.SourcePath, FileName = o.FileName, Extension = o.Extension,
                    FileSizeBytes = o.FileSizeBytes, LastModifiedUtc = o.LastModifiedUtc, IndexedAtUtc = o.IndexedAtUtc,
                    Title = o.Title, Artist = o.Artist, Album = o.Album,
                },
                sourceRoot))
            .Where(a => providers.Contains(a.Provider)
                // The trackers are lists held in memory, and their answers carry the asking song's own credit.
                && a.Provider is not (EnrichmentProvider.Tracker or EnrichmentProvider.YeTracker)
                && (a is { Status: ProviderAttemptStatus.Matched, MatchedDataJson: not null }
                    || (a.Status == ProviderAttemptStatus.NoMatch && a.NextRetryAfterUtc > now)))
            .OrderBy(a => a.Status)
            .DistinctBy(a => a.Provider)
            .Select(a => new StoredFileMatch(a.Provider, a.Status, AnswerFor(song, a)))];
    }

    /// <summary>
    /// The answer as <paramref name="song"/> would have got it. A provider that names no album artist
    /// is stored with the one of the song it was asked for, which is that account's own tag.
    /// </summary>
    private static string? AnswerFor(SongMetadata song, SongProviderAttempt attempt)
    {
        if (attempt.MatchedDataJson is null || JsonSerializer.Deserialize<EnrichmentProviderResult>(attempt.MatchedDataJson) is not { } answer)
            return null;
        var namesAlbumArtist = attempt.Provider switch
        {
            EnrichmentProvider.AcoustID => !string.IsNullOrWhiteSpace(answer.Artist),
            EnrichmentProvider.MusicBrainzWeb => !string.IsNullOrWhiteSpace(answer.AlbumArtistMusicBrainzId),
            _ => false,
        };
        return namesAlbumArtist
            ? attempt.MatchedDataJson
            : JsonSerializer.Serialize(answer with
            {
                AlbumArtist = CatalogResultArtists.Resolve(song, answer.Artist, answer.Artists).AlbumArtist,
            });
    }

    /// <summary>
    /// The attempts made with the names the file arrived with (<paramref name="arrived"/>). A fingerprint
    /// lookup records no names, so it counts when a name search with those names ran in the same pass.
    /// </summary>
    private static IEnumerable<SongProviderAttempt> AskedWithArrivalNames(
        List<SongProviderAttempt> attempts, SongMetadata arrived, string? sourceRoot)
    {
        var searches = attempts
            .Where(a => a.SearchQuery is not null && a.SearchQuery == ProviderSearchQuery.For(a.Provider, arrived, sourceRoot))
            .ToList();
        return searches.Concat(attempts.Where(a => a.Provider == EnrichmentProvider.AcoustID
            && searches.Any(s => (s.AttemptedAtUtc - a.AttemptedAtUtc).Duration() <= SamePass)));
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

    internal sealed class FileLock(SemaphoreSlim gate, string? storagePath) : IDisposable
    {
        private int _released;

        public string? StoragePath { get; } = storagePath;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }
}
