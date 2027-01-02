using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Hosted storage: moves a song to a better file of the same recording that the instance already stores for
/// another account. Nothing is downloaded, and it works for every account in both directions, except the demo.
/// <para>
/// A song only moves when the two files are certainly the same recording. All of this has to hold:
/// </para>
/// <list type="bullet">
/// <item>Everything <see cref="StoredTrackLookup"/> asks of a file for a request, for both files and for every
/// song on them: no other version, no clean edit, no report, no doubtful match.</item>
/// <item>Both have the same ISRC. The explicit and the clean edition of a song have different ones, and it is
/// the only explicit flag a stored song has.</item>
/// <item>Lengths within a second, and the whole audio agrees, by fingerprint and sample by sample
/// (<see cref="WholeTrackMatch"/>).</item>
/// <item>Neither file was picked by hand, and the song's own file is one the app stored: a file in somebody's
/// own music folder is left alone.</item>
/// <item>A member only gets a file that is known to be open to everybody (<see cref="StoredFileSource"/>).</item>
/// <item>The other file is clearly better (<see cref="IsClearlyBetter"/>).</item>
/// </list>
/// <para>
/// The song keeps its id, tags, lyrics, likes and dates. The old file stays on disk. Nothing is written to
/// the account's History, it does not count towards the daily download limit, and logs name ids only.
/// </para>
/// </summary>
internal sealed class SharedUpgradeSweep(
    MusicHoarderDbContext db,
    AudioAssetRegistry assetRegistry,
    StoredTrackReuse storedTracks,
    IFpcalcService fpcalc,
    IMonoDecoder decoder,
    IOptionsMonitor<MusicEnricherOptions> options,
    TimeProvider time,
    ILogger<SharedUpgradeSweep> logger)
{
    /// <summary>Pairs compared per pass. Each reads two whole files.</summary>
    internal const int MaxComparisonsPerPass = 100;

    private const int LookupBatchSize = 50;
    // The decoder stops after this, and audio nobody compared does not count as the same. The better file may be a second longer.
    private const int MaxTrackSeconds = FfmpegMonoDecoder.MaxSeconds - 1;
    private static readonly TimeSpan MaxLengthDifference = TimeSpan.FromSeconds(1);

    /// <summary>A player reads a song in parts, so its file is not changed while somebody may be listening.</summary>
    private static readonly TimeSpan QuietAfterPlay = TimeSpan.FromHours(2);

    /// <summary>Moves songs to better files and returns how many moved.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (opts.StorageMode != StorageMode.Hosted || !opts.EnableAutomaticQualityUpgrades)
            return 0;

        var candidates = await FindCandidatesAsync(ct);
        var moved = 0;
        var comparisonsLeft = MaxComparisonsPerPass;
        foreach (var ids in candidates.Chunk(LookupBatchSize))
        {
            db.ChangeTracker.Clear();
            var songs = await Upgradable().AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
            var better = await FindBetterFilesAsync(songs, ct);
            foreach (var song in songs)
            {
                foreach (var pair in better.GetValueOrDefault(song.Id) ?? [])
                {
                    var match = await KnownMatchAsync(pair, ct);
                    if (match is null)
                    {
                        if (comparisonsLeft == 0)
                            break;
                        comparisonsLeft--;
                        match = await CompareAsync(pair, ct);
                    }
                    if (match is not { IsSameAudio: true } || !await MoveAsync(song, pair, ct))
                        continue;
                    moved++;
                    break;
                }
            }
            if (comparisonsLeft == 0)
                break;
        }

        if (moved > 0)
            logger.LogInformation("Moved {Count} song(s) to a better stored file of the same recording", moved);
        return moved;
    }

    /// <summary>
    /// Lossless over lossy, or the same format at a clearly higher bitrate. Bitrates of different lossy formats
    /// say little about which sounds better, and two lossless files hold the same audio.
    /// </summary>
    internal static bool IsClearlyBetter(string container, int? bitrate, string thanContainer, int? thanBitrate)
    {
        var tier = AudioQuality.TierFor("." + container);
        var thanTier = AudioQuality.TierFor("." + thanContainer);
        if (tier == AudioCodecTier.Unknown || thanTier != AudioCodecTier.Lossy)
            return false;
        return tier > AudioCodecTier.Lossy
            || (container == thanContainer && bitrate >= thanBitrate * 1.25);
    }

    /// <summary>
    /// Songs whose ISRC another song has on a clearly better file, and that no earlier comparison ruled out. In
    /// random order: a file that cannot be read must not take the same place in every pass.
    /// </summary>
    private async Task<int[]> FindCandidatesAsync(CancellationToken ct)
    {
        var withFile = db.Songs
            .IgnoreQueryFilters()
            .ExcludingDemoTenant()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && s.Isrc != null && s.Isrc.Replace("-", "").Trim() != "" && s.AudioAssetId != null);
        var onSeveralFiles = withFile
            .GroupBy(s => s.Isrc!.Trim().ToUpper().Replace("-", ""))
            .Where(g => g.Select(s => s.AudioAssetId).Distinct().Count() > 1)
            .Select(g => g.Key);
        var rows = await withFile
            .Where(s => onSeveralFiles.Contains(s.Isrc!.Trim().ToUpper().Replace("-", "")))
            .Join(db.AudioAssets.Where(a => a.PurgedAtUtc == null), s => s.AudioAssetId, a => a.Id, (s, a) => new
            {
                s.Id,
                Isrc = s.Isrc!.Trim().ToUpper().Replace("-", ""),
                AssetId = a.Id,
                a.Container,
                a.Bitrate,
            })
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        var upgradable = (await Upgradable().Where(s => onSeveralFiles.Contains(s.Isrc!.Trim().ToUpper().Replace("-", "")))
            .Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        var assetIds = rows.Select(r => r.AssetId).Distinct().ToList();
        var ruledOut = (await db.AudioAssetComparisons.AsNoTracking()
                .Where(c => assetIds.Contains(c.LowAssetId) && assetIds.Contains(c.HighAssetId))
                .ToListAsync(ct))
            .Where(c => !MatchOf(c).IsSameAudio)
            .Select(c => (c.LowAssetId, c.HighAssetId))
            .ToHashSet();

        var candidates = rows
            .GroupBy(r => r.Isrc)
            .SelectMany(same => same
                .Where(song => upgradable.Contains(song.Id) && same.Any(other =>
                    IsClearlyBetter(other.Container, other.Bitrate, song.Container, song.Bitrate)
                    && !ruledOut.Contains(PairKey(song.AssetId, other.AssetId))))
                .Select(song => song.Id))
            .ToArray();
        Random.Shared.Shuffle(candidates);
        return candidates;
    }

    /// <summary>The songs whose file may be replaced, as far as their own rows tell.</summary>
    private IQueryable<SongMetadata> Upgradable()
    {
        var quietSince = time.GetUtcNow().UtcDateTime - QuietAfterPlay;
        return db.Songs
            .IgnoreQueryFilters()
            .ExcludingDemoTenant()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate && s.DuplicateKeeperPinnedAtUtc == null
                && s.EnrichmentStatus == EnrichmentStatus.Matched
                && s.LibraryBuildStatus == LibraryBuildStatus.Done
                && s.AudioAssetId != null
                && s.Isrc != null && s.Isrc.Replace("-", "").Trim() != ""
                && (s.LastPlayedAtUtc == null || s.LastPlayedAtUtc < quietSince))
            .Where(s => !db.UpgradeRequests.IgnoreQueryFilters().Any(u => u.SongId == s.Id
                && (u.Status == UpgradeRequestStatus.Queued
                    || u.Status == UpgradeRequestStatus.Searching
                    || u.Status == UpgradeRequestStatus.Downloading
                    || u.Status == UpgradeRequestStatus.AwaitingIngest)));
    }

    /// <summary>Song id → its file and each clearly better one that everything but the audio says is the same recording, best first.</summary>
    private async Task<Dictionary<int, List<Pair>>> FindBetterFilesAsync(IReadOnlyCollection<SongMetadata> songs, CancellationToken ct)
    {
        var better = new Dictionary<int, List<Pair>>();
        var matches = await StoredTrackLookup.FindForSongsAsync(db, songs, options.CurrentValue, ct);
        foreach (var song in songs)
        {
            var files = matches.GetValueOrDefault(song.Id) ?? [];
            if (files.Find(f => f.AssetId == song.AudioAssetId) is not { } own || !MayBeReplaced(song, own))
                continue;
            var pairs = files
                .Where(f => IsClearlyBetter(f.Container, f.Bitrate, own.Container, own.Bitrate)
                    && f.DurationMs is { } length && own.DurationMs is { } ownLength
                    && ownLength <= MaxTrackSeconds * 1000
                    && Math.Abs(length - ownLength) <= MaxLengthDifference.TotalMilliseconds)
                .OrderByDescending(f => AudioQuality.Score("." + f.Container, f.Bitrate))
                .ThenBy(f => f.AssetId)
                .Select(f => new Pair(own, f))
                .ToList();
            if (pairs.Count == 0)
                continue;

            var trusted = await TrustedFilesAsync(ProviderIdentity.NormalizeIsrc(song.Isrc), [own, .. pairs.Select(p => p.Better)], ct);
            var theirs = await FilesOfAsync(song, [.. pairs.Select(p => p.Better)], ct);
            pairs.RemoveAll(p => !trusted.Contains(p.Own.AssetId) || !trusted.Contains(p.Better.AssetId) || theirs.Contains(p.Better.AssetId));
            if (pairs.Count > 0 && !LibraryOwner.Owns(song.OwnerUserId))
            {
                // Nobody asked for this file, so YouTube is not asked about it either.
                var sources = await StoredFileSource.FindAsync(db, [.. pairs.Select(p => p.Better)], options.CurrentValue, ct);
                pairs.RemoveAll(p => !sources[p.Better.AssetId].IsOpenToEverybody);
            }
            if (pairs.Count > 0)
                better[song.Id] = pairs;
        }
        return better;
    }

    /// <summary>
    /// Only a file the app stored itself: in the content store, a download registered where it landed, or the
    /// library copy of a download whose staged source is gone.
    /// </summary>
    private bool MayBeReplaced(SongMetadata song, StoredTrack own) =>
        song.IsSourceReleased
        || assetRegistry.ContentStoreSha(song.SourcePath) is not null
        || (own.StoragePath == AudioAssetRegistry.NormalizePath(song.SourcePath)
            && SongOriginResolver.IsUnder(song.SourcePath, options.CurrentValue.DownloadDirectory));

    /// <summary>
    /// The files every live song on which is matched to <paramref name="isrc"/>, and none was picked by hand.
    /// Asked about the file, so it also sees a song the lookup did not find because it carries other ids.
    /// </summary>
    private async Task<HashSet<int>> TrustedFilesAsync(string isrc, IReadOnlyList<StoredTrack> files, CancellationToken ct)
    {
        var ids = files.Select(f => f.AssetId).ToList();
        var paths = files.Select(f => f.StoragePath).ToList();
        var players = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ExcludingDemoTenant()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic
                && ((s.AudioAssetId != null && ids.Contains(s.AudioAssetId.Value))
                    || (s.AudioAssetId == null && s.SourceReleasedAtUtc == null && paths.Contains(s.SourcePath))))
            .Select(s => new
            {
                s.AudioAssetId,
                s.SourcePath,
                s.Isrc,
                s.EnrichmentStatus,
                PickedByHand = s.DuplicateKeeperPinnedAtUtc != null || db.WishlistItems.IgnoreQueryFilters().Any(w =>
                    (w.SourceUrl != null || w.PreferredDownloadProvider != null || w.DownloadedFromPickedProvider)
                    && (w.DownloadedSongId == s.Id || (w.OwnerUserId == s.OwnerUserId && w.DownloadedFilePath == s.SourcePath))),
            })
            .ToListAsync(ct);
        return files
            .Where(f =>
            {
                var onFile = players.Where(p => p.AudioAssetId is { } id ? id == f.AssetId : p.SourcePath == f.StoragePath).ToList();
                return onFile.Count > 0 && onFile.All(p => !p.PickedByHand
                    && p.EnrichmentStatus == EnrichmentStatus.Matched
                    && ProviderIdentity.NormalizeIsrc(p.Isrc) == isrc);
            })
            .Select(f => f.AssetId)
            .ToHashSet();
    }

    /// <summary>The <paramref name="files"/> the account of <paramref name="song"/> has another song on, or removed one from.</summary>
    private async Task<HashSet<int>> FilesOfAsync(SongMetadata song, IReadOnlyList<StoredTrack> files, CancellationToken ct)
    {
        var ids = files.Select(f => f.AssetId).ToList();
        var paths = files.SelectMany(f => new[] { f.StoragePath, storedTracks.PathOf(f) }).ToList();
        var theirs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == song.OwnerUserId && s.Id != song.Id
                && ((s.AudioAssetId != null && ids.Contains(s.AudioAssetId.Value)) || paths.Contains(s.SourcePath)))
            .Select(s => new { s.AudioAssetId, s.SourcePath })
            .ToListAsync(ct);
        return files
            .Where(f => theirs.Any(s => s.AudioAssetId == f.AssetId || s.SourcePath == f.StoragePath || s.SourcePath == storedTracks.PathOf(f)))
            .Select(f => f.AssetId)
            .ToHashSet();
    }

    private async Task<WholeTrackMatch?> KnownMatchAsync(Pair pair, CancellationToken ct)
    {
        var (low, high) = PairKey(pair.Own.AssetId, pair.Better.AssetId);
        return await db.AudioAssetComparisons.AsNoTracking().FirstOrDefaultAsync(c => c.LowAssetId == low && c.HighAssetId == high, ct)
            is { } known ? MatchOf(known) : null;
    }

    /// <summary>Reads both files from start to end and stores how they agree. Null when either cannot be read now.</summary>
    private async Task<WholeTrackMatch?> CompareAsync(Pair pair, CancellationToken ct)
    {
        // The measurement is stored for the assets' bytes, so it has to be made on those bytes.
        if (!await BothHoldAsync(pair, ct))
            return null;

        var length = MaxTrackSeconds + (int)MaxLengthDifference.TotalSeconds;
        var own = (await fpcalc.GetFingerprintAsync(pair.Own.StoragePath, length, ct)).Result;
        var better = own is null ? null : (await fpcalc.GetFingerprintAsync(pair.Better.StoragePath, length, ct)).Result;
        if (WholeTrackMatch.Between(own?.Fingerprint, better?.Fingerprint) is not { } match)
            return null;
        if (match.FingerprintsAgree)
        {
            var ownAudio = await decoder.DecodeAsync(pair.Own.StoragePath, ct);
            var betterAudio = ownAudio is null ? null : await decoder.DecodeAsync(pair.Better.StoragePath, ct);
            if (ownAudio is null || betterAudio is null
                || DecodedAudioDifference.Worst(ownAudio, betterAudio, BandSpectrogram.SampleRate) is not { } worst)
                return null;
            match = match with { WorstMoment = worst };
        }

        var (low, high) = PairKey(pair.Own.AssetId, pair.Better.AssetId);
        db.AudioAssetComparisons.Add(new AudioAssetComparison
        {
            LowAssetId = low,
            HighAssetId = high,
            Similarity = match.Similarity,
            WorstStretch = match.WorstStretch,
            ExtraFrames = match.ExtraFrames,
            WorstMoment = match.WorstMoment,
            ComparedAtUtc = time.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);
        return match;
    }

    private async Task<bool> BothHoldAsync(Pair pair, CancellationToken ct) =>
        await assetRegistry.StillHoldsAsync(pair.Own.StoragePath, pair.Own.Sha256, ct)
        && await assetRegistry.StillHoldsAsync(pair.Better.StoragePath, pair.Better.Sha256, ct);

    /// <summary>
    /// Points the song at the better file, if everything found before still holds. Its path becomes the file's
    /// path in the content store, as for a reused file, so it never shows or depends on another account's folder.
    /// </summary>
    private async Task<bool> MoveAsync(SongMetadata seen, Pair pair, CancellationToken ct)
    {
        // Without a cover in the file the album would lose the picture it shows now.
        var hasCover = StoredTrackReuse.HasEmbeddedCover(pair.Better.StoragePath, pair.Better.Container);
        if ((seen.HasCoverArt && !hasCover)
            // The comparison may be an old one, and a file registered in place can change.
            || !await BothHoldAsync(pair, ct)
            || !await storedTracks.EnsureStoredAsync(pair.Better, ct))
            return false;
        var path = storedTracks.PathOf(pair.Better);

        using var claim = await AudioAssetRegistry.ClaimAsync(ct);
        db.ChangeTracker.Clear();
        var song = await Upgradable().FirstOrDefaultAsync(s => s.Id == seen.Id && s.AudioAssetId == pair.Own.AssetId, ct);
        if (song is null || song.SourcePath != seen.SourcePath)
            return false;
        // A report, an edit or a removal may have come in while the files were read.
        var now = (await FindBetterFilesAsync([song], ct)).GetValueOrDefault(song.Id);
        if (now?.Any(p => p.Own.AssetId == pair.Own.AssetId && p.Better.AssetId == pair.Better.AssetId) != true)
            return false;

        try
        {
            // The scanner ignores a file in the store that no asset is stored at, so publishing first is safe.
            if (!File.Exists(path))
                DownloadPublication.Publish(path);
            await PointAtAsync(song, pair, path, hasCover, ct);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbUpdateException)
        {
            logger.LogWarning(ex, "Could not move song {SongId} to stored file {AssetId}", song.Id, pair.Better.AssetId);
            // Or the next save would write this move after all, without the claim or the checks.
            db.ChangeTracker.Clear();
            return false;
        }
        logger.LogInformation("Song {SongId} moved from stored file {OldAssetId} to {AssetId}", song.Id, pair.Own.AssetId, pair.Better.AssetId);
        return true;
    }

    private async Task PointAtAsync(SongMetadata song, Pair pair, string path, bool hasCover, CancellationToken ct)
    {
        var oldPath = song.SourcePath;
        var wasReleased = song.IsSourceReleased;
        var indexedAt = song.IndexedAtUtc;
        var file = new FileInfo(path);
        song.ApplySourceUpgrade(
            path, file.Length, file.Name, file.Extension, file.LastWriteTimeUtc, pair.Better.Bitrate,
            pair.Better.Fingerprint ?? song.Fingerprint, pair.Better.DurationSeconds, pair.Better.DurationMs);
        // The daily download limit counts songs by when they were indexed. Nothing was downloaded here.
        song.IndexedAtUtc = indexedAt;
        song.HasCoverArt = hasCover;
        SetReplayGain(song, path);
        // Playback prefers a library copy an earlier folder-mode build made, and that is the old file.
        song.DestinationPath = null;
        song.MarkBuiltInPlace();

        var assets = await db.AudioAssets.Where(a => a.Id == pair.Own.AssetId || a.Id == pair.Better.AssetId).ToDictionaryAsync(a => a.Id, ct);
        // Not the file its asset is stored at: that can be somebody else's own, which they never left.
        if (!wasReleased)
            AudioAssetRegistry.MarkLeft(assets[pair.Own.AssetId], oldPath, returnsOnPurge: LibraryOwner.Owns(song.OwnerUserId));
        assetRegistry.Link(song, assets[pair.Better.AssetId], path, storageKnownPresent: true);

        await WishlistDownloadProcessor.FollowMovedSongAsync(db, song, oldPath, ct);
        // How the old file was fetched says nothing about this one.
        foreach (var request in await db.WishlistItems.IgnoreQueryFilters().Where(w => w.DownloadedSongId == song.Id).ToListAsync(ct))
            (request.DownloadProvider, request.FallbackFromProvider, request.DownloadedSourceId) = (null, null, null);
    }

    // The same recording can be stored at another volume, and the gain is measured per file.
    private static void SetReplayGain(SongMetadata song, string path)
    {
        var gain = default(ReplayGainTags);
        try
        {
            using var file = TagLib.File.Create(path);
            gain = ReplayGainTagReader.Read(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
        }
        (song.ReplayGainTrackGain, song.ReplayGainTrackPeak) = (gain.TrackGain, gain.TrackPeak);
        (song.ReplayGainAlbumGain, song.ReplayGainAlbumPeak) = (gain.AlbumGain, gain.AlbumPeak);
    }

    private static (int Low, int High) PairKey(int a, int b) => a < b ? (a, b) : (b, a);

    private static WholeTrackMatch MatchOf(AudioAssetComparison c) => new(c.Similarity, c.WorstStretch, c.ExtraFrames, c.WorstMoment);

    private sealed record Pair(StoredTrack Own, StoredTrack Better);
}
