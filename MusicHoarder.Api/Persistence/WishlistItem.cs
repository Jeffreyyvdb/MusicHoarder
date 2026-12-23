using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using MusicHoarder.Api.Matching;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Outcome of a single download provider during a wishlist download attempt.
/// Persisted as JSON on <see cref="WishlistItem.ProviderAttemptsJson"/> so fallback preserves
/// every provider name, status, and error message instead of overwriting earlier failures.
/// </summary>
public sealed record WishlistProviderAttempt(
    string Provider,
    string Status,
    string? Error = null);

/// <summary>
/// Lifecycle of a single wishlisted track.
/// <c>Pending → Downloading → Downloaded | Failed | NotFound</c>, or <c>SkippedOwned</c> when the track
/// is already in the local library (an exact <c>InLibrary</c> match in the Spotify match cache).
/// <para>
/// <see cref="Failed"/> is terminal only when <see cref="WishlistItem.NextAttemptAtUtc"/> is null. With a
/// timestamp set the row is a scheduled retry: the download sweep claims it again once that time has
/// passed (exponential backoff, capped by <c>MusicEnricher:WishlistDownloadMaxAttempts</c>; a
/// provider that was merely unreachable never consumes an attempt). A manual retry always resets both.
/// </para>
/// </summary>
public enum WishlistItemStatus
{
    Pending,
    SkippedOwned,
    Downloading,
    Downloaded,
    Failed,
    NotFound,
}

/// <summary>
/// Who put this item on the wishlist. Mirrors <c>UpgradeRequest.Trigger</c>: a discriminator on the
/// work row telling app-generated work from user-generated work. <see cref="UserRequested"/> is
/// <c>0</c> so every pre-existing item keeps top download priority with no backfill.
/// </summary>
public enum WishlistItemOrigin
{
    /// <summary>The owner asked for it — Spotify liked songs, a playlist, a Deezer discover list, a YouTube playlist, a URL import.</summary>
    UserRequested = 0,

    /// <summary>
    /// Queued by <c>AlbumCompletionSweep</c> to fill in an album the owner already holds part of.
    /// Claimed by the downloader strictly after every <see cref="UserRequested"/> item.
    /// </summary>
    AlbumCompletion = 1,

    /// <summary>
    /// The owner asked for a whole release from an artist's discography ("Get album", "Get
    /// discography"). Claimed with <see cref="UserRequested"/> work — a person asked for it.
    /// </summary>
    ArtistRequest = 2,

    /// <summary>
    /// A new release of an artist the owner follows, queued by <c>ArtistMonitorSweep</c>. Claimed after
    /// what a person asked for and before album completion.
    /// </summary>
    ArtistMonitor = 3,
}

public static class WishlistItemOrigins
{
    /// <summary>
    /// The download queue's order: what a person asked for, then what a follow found, then album
    /// completion. The enum's numbers are stored and cannot be reordered (ArtistMonitor = 3 must still
    /// beat AlbumCompletion = 1), so the order lives here, as an expression EF translates —
    /// <c>.OrderBy(WishlistItemOrigins.ClaimOrder)</c>, never <c>OrderBy(w => w.Origin)</c>.
    /// </summary>
    public static readonly System.Linq.Expressions.Expression<Func<WishlistItem, int>> ClaimOrder = w =>
        w.Origin == WishlistItemOrigin.UserRequested || w.Origin == WishlistItemOrigin.ArtistRequest ? 0
        : w.Origin == WishlistItemOrigin.ArtistMonitor ? 1
        : 2;

    private static readonly Func<WishlistItem, int> CompiledClaimOrder = ClaimOrder.Compile();

    /// <summary><see cref="ClaimOrder"/> for one origin, outside a query.</summary>
    public static int ClaimPriority(WishlistItemOrigin origin) => CompiledClaimOrder(new WishlistItem { Origin = origin });

    /// <summary>
    /// The intent of a song from the origins of every wishlist item linked to it. Explicit is absorbing:
    /// the song is an album fill only when album completion is the only thing that asked for it.
    /// </summary>
    public static SongAcquisitionIntent IntentOf(IEnumerable<WishlistItemOrigin> origins)
    {
        var list = origins.ToList();
        return list.Count > 0 && list.All(o => o == WishlistItemOrigin.AlbumCompletion)
            ? SongAcquisitionIntent.AlbumFill
            : SongAcquisitionIntent.Explicit;
    }
}

/// <summary>
/// One Spotify track the owner wants to acquire. The downloader fetches it into the source directory,
/// where the existing scan→fingerprint→enrich→build pipeline ingests it like any other file. Spotify
/// metadata is denormalized so the row stands alone even after the source playlist is removed.
/// </summary>
public class WishlistItem
{
    public int Id { get; set; }

    /// <summary>Owner of this wishlist item — Spotify accounts are per-user.</summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>
    /// The source that introduced this item. Nullable + <c>OnDelete.SetNull</c> so removing a source
    /// keeps already-acquired tracks. Always null for <see cref="WishlistItemOrigin.AlbumCompletion"/>
    /// items — a <see cref="WishlistSource"/> models a remote collection with a sync loop, which album
    /// completion has none of.
    /// </summary>
    public int? WishlistSourceId { get; set; }
    public WishlistSource? WishlistSource { get; set; }

    /// <summary>Whether the owner asked for this track or album completion queued it.</summary>
    public WishlistItemOrigin Origin { get; set; } = WishlistItemOrigin.UserRequested;

    /// <summary>
    /// The album this item was queued to complete. Set for album-shaped origins
    /// (<see cref="WishlistItemOrigin.AlbumCompletion"/>, <see cref="WishlistItemOrigin.ArtistRequest"/>,
    /// <see cref="WishlistItemOrigin.ArtistMonitor"/>), where it is both the provenance and the
    /// dedupe key: the sweep loads every item for an album — <em>any</em> status — and skips canonical
    /// tracks it already has a row for, so terminal <see cref="WishlistItemStatus.Failed"/> /
    /// <see cref="WishlistItemStatus.NotFound"/> rows act as permanent tombstones. (A Failed row with a
    /// scheduled <see cref="NextAttemptAtUtc"/> is still in flight, not a tombstone — the cross-album
    /// claim check treats it as such.)
    /// <para>
    /// Deliberately keyed to the album and not to a <see cref="CanonicalAlbumTrack"/>:
    /// <c>CanonicalAlbumFetchService.UpsertReconciled</c> deletes and recreates every track row on each
    /// re-fetch, so a per-track FK would null itself out and re-open every tombstone.
    /// </para>
    /// </summary>
    public int? CanonicalAlbumId { get; set; }
    public CanonicalAlbum? CanonicalAlbum { get; set; }

    /// <summary>
    /// Spotify track id — the acquisition key the lossless download provider resolves to a source, not
    /// just provenance. Carried over from the source for Spotify-sourced items, and resolved from the
    /// canonical tracklist for <see cref="WishlistItemOrigin.AlbumCompletion"/> ones
    /// (<c>IAlbumCompletionIdentityResolver</c>). Null for Deezer-sourced items with no resolved
    /// Spotify equivalent, and for anything the resolver could not identify confidently.
    /// </summary>
    [MaxLength(64)]
    public string? SpotifyTrackId { get; set; }

    /// <summary>Deezer track id; set for items sourced from a Deezer discover playlist.</summary>
    [MaxLength(64)]
    public string? DeezerTrackId { get; set; }

    /// <summary>
    /// Direct source URL for items tied to one exact video: a pasted YouTube link, or an entry of a
    /// synced YouTube playlist. When set, the downloader fetches this exact URL instead of searching by
    /// artist/title — the only way to acquire a specific YouTube remix/edit that has no
    /// Spotify/streaming equivalent. Null for Spotify- and Deezer-sourced items, which resolve by
    /// identity through the provider chain.
    /// </summary>
    [MaxLength(2048)]
    public string? SourceUrl { get; set; }

    /// <summary>
    /// The YouTube video id behind <see cref="SourceUrl"/>, when that is a YouTube video. The dedupe key
    /// for YouTube playlist sync, the same way <see cref="SpotifyTrackId"/> and
    /// <see cref="DeezerTrackId"/> are for their sources. Items imported before this column existed
    /// carry the id only inside <see cref="SourceUrl"/>, and the sync reads it from there.
    /// </summary>
    [MaxLength(32)]
    public string? YouTubeVideoId { get; set; }

    [MaxLength(512)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(512)]
    public string Artist { get; set; } = string.Empty;

    [MaxLength(512)]
    public string? Album { get; set; }

    private string? _isrc;
    /// <summary>International Standard Recording Code, when Spotify surfaces it. Used by future ISRC-matching downloaders.</summary>
    [MaxLength(32)]
    public string? Isrc
    {
        get => _isrc;
        set
        {
            _isrc = value;
            NormalizedIsrc = ProviderIdentity.NormalizeIsrcOrNull(value);
        }
    }

    /// <summary>
    /// Normalized <see cref="Isrc"/> (trimmed, uppercased, hyphens removed; null when blank) so
    /// cross-tenant reuse lookups can use a partial B-tree index instead of transforming <see cref="Isrc"/> in SQL.
    /// </summary>
    [MaxLength(32)]
    public string? NormalizedIsrc { get; private set; }

    /// <summary>Recomputes <see cref="NormalizedIsrc"/> from <see cref="Isrc"/> without marking <see cref="Isrc"/> modified.</summary>
    public void RefreshNormalizedIsrc() =>
        NormalizedIsrc = ProviderIdentity.NormalizeIsrcOrNull(_isrc);

    public int DurationMs { get; set; }

    [MaxLength(1024)]
    public string? AlbumArt { get; set; }

    /// <summary>When the track was added/liked on Spotify (drives "newest first" and sync diffing).</summary>
    public DateTime? SpotifyAddedAtUtc { get; set; }

    public WishlistItemStatus Status { get; set; } = WishlistItemStatus.Pending;

    /// <summary>Name of the <c>IDownloadProvider</c> that produced (or last attempted) the file, e.g. "yt-dlp".</summary>
    [MaxLength(64)]
    public string? DownloadProvider { get; set; }

    /// <summary>
    /// Set when the file came from a provider positioned <em>after</em> one that was unreachable at the
    /// time (e.g. yt-dlp delivered because the spotiflac sidecar was mid-redeploy): the name of the
    /// preferred provider that was skipped. Provenance only — it is never cleared. The automatic quality
    /// upgrade sweep uses it to offer the song to that provider first once it is back.
    /// </summary>
    [MaxLength(64)]
    public string? FallbackFromProvider { get; set; }

    /// <summary>
    /// Earliest time the download sweep may claim this <see cref="WishlistItemStatus.Failed"/> row again.
    /// Null on a Failed row means parked (attempt cap reached, or a legacy failure) until a manual retry.
    /// Ignored for every other status.
    /// </summary>
    public DateTime? NextAttemptAtUtc { get; set; }

    /// <summary>The longest <see cref="DownloadedFilePath"/> the column holds.</summary>
    public const int MaxPathLength = 2048;

    /// <summary>Absolute path of the downloaded file under the source directory, once fetched.</summary>
    [MaxLength(MaxPathLength)]
    public string? DownloadedFilePath { get; set; }

    /// <summary>
    /// Per-item override of <c>MusicEnricher:DownloadMusicVideos</c>: the "Also download the music
    /// video" choice made in the import dialog. Null (playlist-synced items, older rows) follows the
    /// server flag.
    /// </summary>
    public bool? DownloadMusicVideo { get; set; }

    /// <summary>
    /// Absolute path of the companion music video (mp4), when the item's effective music-video
    /// setting (<see cref="DownloadMusicVideo"/> ?? <c>MusicEnricher:DownloadMusicVideos</c>) was on
    /// for this download. Carried here until the scanner ingests the audio file and
    /// <c>LinkDownloadedItemsAsync</c> promotes it to a <see cref="SongMusicVideo"/> row.
    /// </summary>
    [MaxLength(2048)]
    public string? DownloadedVideoFilePath { get; set; }

    [MaxLength(32)]
    public string? DownloadedVideoYouTubeId { get; set; }

    /// <summary>
    /// The provider's id for the media the audio was taken from (yt-dlp: the YouTube video id, also for
    /// a search result), when the provider reports one. Provenance: it is what a report of a wrong
    /// download records as the source that was wrong.
    /// </summary>
    [MaxLength(128)]
    public string? DownloadedSourceId { get; set; }

    /// <summary>
    /// True when the audio was extracted by yt-dlp from the <em>same</em> YouTube video the clip was
    /// downloaded from — sync offset is then 0 by construction (<see cref="MusicVideoSyncSource.SameSource"/>).
    /// </summary>
    public bool DownloadedVideoIsSameSource { get; set; }

    /// <summary>
    /// The ingested library song this item resolved to (linked after the scanner picks up the file, or
    /// the already-owned song for a <see cref="WishlistItemStatus.SkippedOwned"/> item).
    /// </summary>
    public int? DownloadedSongId { get; set; }
    public SongMetadata? DownloadedSong { get; set; }

    public int AttemptCount { get; set; }

    [MaxLength(2048)]
    public string? LastError { get; set; }

    /// <summary>
    /// JSON-serialized list of <see cref="WishlistProviderAttempt"/> recorded during the most recent
    /// download chain execution. Preserves every attempted provider's name, status, and error message.
    /// </summary>
    [MaxLength(4096)]
    public string? ProviderAttemptsJson { get; set; }

    /// <summary>
    /// Optional provider name requested by the user on a targeted retry (e.g. "yt-dlp" when picking
    /// a YouTube candidate). Honored on the next download attempt and then cleared.
    /// </summary>
    [MaxLength(64)]
    public string? PreferredDownloadProvider { get; set; }

    /// <summary>
    /// The current download came from the provider somebody picked for it (<see cref="PreferredDownloadProvider"/>,
    /// which is cleared once it was tried). A shared upgrade never replaces such a file.
    /// </summary>
    public bool DownloadedFromPickedProvider { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    private static readonly JsonSerializerOptions AttemptsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Deserializes <see cref="ProviderAttemptsJson"/> into a structured list.</summary>
    public IReadOnlyList<WishlistProviderAttempt> GetProviderAttempts() =>
        ParseProviderAttempts(ProviderAttemptsJson);

    /// <summary>Parses a stored <see cref="ProviderAttemptsJson"/> value, tolerating null or malformed JSON.</summary>
    public static IReadOnlyList<WishlistProviderAttempt> ParseProviderAttempts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<WishlistProviderAttempt>>(json, AttemptsJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Persists the structured provider attempts from a download chain run, truncating individual
    /// error messages if needed so the serialized JSON stays within the column's 4096-character limit.
    /// </summary>
    public void SetProviderAttempts(IReadOnlyList<WishlistProviderAttempt>? attempts)
    {
        if (attempts is null || attempts.Count == 0)
        {
            ProviderAttemptsJson = null;
            return;
        }

        const int maxTotal = 4096;
        var maxErrorLen = Math.Max(64, (maxTotal / Math.Max(1, attempts.Count)) - 128);
        var trimmed = attempts
            .Select(a => a with
            {
                Error = a.Error is not null && a.Error.Length > maxErrorLen
                    ? a.Error[..maxErrorLen]
                    : a.Error,
            })
            .ToList();

        var json = JsonSerializer.Serialize(trimmed, AttemptsJsonOptions);
        if (json.Length > maxTotal)
        {
            var compact = trimmed
                .Select(a => a with { Error = a.Error is not null && a.Error.Length > 120 ? a.Error[..120] : a.Error })
                .ToList();
            json = JsonSerializer.Serialize(compact, AttemptsJsonOptions);
        }

        ProviderAttemptsJson = json.Length <= maxTotal ? json : null;
    }

    /// <summary>Longest backoff between two automatic attempts, whatever the attempt count.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(24);

    /// <summary>
    /// A provider was reached and the attempt genuinely failed: count it, and schedule the next attempt
    /// with exponential backoff (<paramref name="retryBaseMinutes"/> · 2^(attempts-1), capped at
    /// <see cref="MaxRetryDelay"/>). Once <paramref name="maxAttempts"/> is reached the row parks
    /// (<see cref="NextAttemptAtUtc"/> null) until a manual <see cref="Requeue"/>.
    /// </summary>
    public void MarkFailed(string? error, int retryBaseMinutes, int maxAttempts, DateTime now)
    {
        Status = WishlistItemStatus.Failed;
        LastError = error;
        AttemptCount += 1;
        NextAttemptAtUtc = AttemptCount >= maxAttempts
            ? null
            : now + Backoff(retryBaseMinutes, AttemptCount);
        UpdatedAtUtc = now;
    }

    /// <summary>
    /// The preferred provider was down and nothing after it produced a file: that provider never tried
    /// the track, so the attempt count is untouched and the row waits as long as it would after
    /// <paramref name="backoffAttempt"/> counted attempts (1 is one base delay). An outage of any length
    /// can therefore never park an item.
    /// </summary>
    public void Defer(string provider, string? error, int retryBaseMinutes, int backoffAttempt, DateTime now)
    {
        Status = WishlistItemStatus.Failed;
        LastError = $"{provider} unavailable: {error ?? "unreachable"}";
        NextAttemptAtUtc = now + Backoff(retryBaseMinutes, backoffAttempt);
        UpdatedAtUtc = now;
    }

    /// <summary>Manual retry: back to Pending with a clean slate, so the next sweep tries the whole chain.</summary>
    public void Requeue(DateTime now)
    {
        Status = WishlistItemStatus.Pending;
        AttemptCount = 0;
        NextAttemptAtUtc = null;
        LastError = null;
        ProviderAttemptsJson = null;
        PreferredDownloadProvider = null;
        UpdatedAtUtc = now;
    }

    private static TimeSpan Backoff(int baseMinutes, int attempt)
    {
        var minutes = baseMinutes * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromMinutes(Math.Min(MaxRetryDelay.TotalMinutes, minutes));
    }
}
