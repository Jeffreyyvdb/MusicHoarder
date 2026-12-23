import { offlineStore } from '#lib/stores/offline.svelte.ts';
import {
  createPasskey,
  signalAccountPasskeys,
  type PasskeySignalInfo
} from '#lib/webauthn-client.ts';
import {
  loginWithPasskey,
  PasskeyRefusedError,
  requestMagicLink,
  UnknownPasskeyError,
  type RequestLinkResult
} from '#lib/auth/login-client.ts';
import type {
  BackgroundJobDetail,
  BackgroundJobId,
  BackgroundWorkSummary
} from '#lib/background-work/types.ts';
import {
  catalogFullUrl,
  coverThumbUrl,
  coverUrlForSong,
  getSongCoverUrl,
  getSongStreamUrl,
  getSongVideoStreamUrl,
  isOwnCoverUrl,
  toPlayerSong
} from '#lib/media-urls.ts';
import { fetchChatShareContext } from '#lib/share-client.ts';
import { API_PREFIX } from '#lib/library-requests.ts';
import { isRefusal } from '#lib/refusal.ts';
import type { LyricsProvenance, LyricsSyncStatus } from '#lib/types.ts';
import {
  ApiError,
  isPermissionError,
  knownErrorMessage,
  nextStreamBackoff,
  PLAYBACK_STREAM_MAX_BACKOFF_MS,
  PLAYBACK_STREAM_MIN_BACKOFF_MS,
  requestJson,
  requestVoid,
  throwIfFailed,
  type ApiErrorDiagnostics,
  type ReconnectingEventSourceOptions,
  type Revalidated
} from '#lib/api/core.ts';
import { fetchCurrentUser, type AuthMe, type AuthRole } from '#lib/api/auth.ts';
import {
  CHAT_STREAM_URL,
  fetchChatConversations,
  markChatRead,
  openChatStream,
  type ChatConversation,
  type ChatDraft,
  type ChatLink,
  type ChatMessage,
  type ChatMessageKind,
  type ChatMessagePage,
  type ChatPerson,
  type ChatShare,
  type ChatStreamHandlers
} from '#lib/api/chat.ts';
import {
  cancelJob,
  fetchInboxDecisionCounts,
  fetchInboxNameCounts,
  fetchLibraryAvailability,
  fetchOverview,
  fetchQualityProgress,
  fetchStorageUsage,
  openProgressStream,
  pauseStep,
  refreshStorageUsage,
  resumeStep,
  type ApiOverview,
  type ApiOverviewActivity,
  type ApiOverviewEnrichment,
  type ApiOverviewScan,
  type InboxDecisionCounts,
  type InboxNameCounts,
  type LibraryAvailability,
  type PipelineStep,
  type ProgressSnapshot,
  type QualityProgress,
  type StepSnapshot,
  type StorageBucket,
  type StorageCategoryKey,
  type StorageOriginKey,
  type StorageRoot,
  type StorageUsageResponse,
  type StorageUsageSnapshot,
  type StorageVolume
} from '#lib/api/overview.ts';
import {
  fetchPlayback,
  openPlaybackStream,
  playbackStreamUrl,
  reportPlaybackState,
  sendPlaybackCommand,
  type PlaybackStreamDevice,
  type PlaybackStreamHandlers
} from '#lib/api/playback-sync.ts';
import {
  addPlaylistSongs,
  createPlaylist,
  deletePlaylist,
  fetchPlaylists,
  importPlaylist,
  removePlaylistSong,
  reorderPlaylistSongs,
  updatePlaylist,
  type LibraryPlaylist,
  type PlaylistImportMatchedTrack,
  type PlaylistImportMatchReason,
  type PlaylistImportPreview,
  type PlaylistImportUnmatchedEntry,
  type PlaylistSource,
  type PlaylistSourceType,
  type PlaylistSongsResult,
  type PlaylistsResponse
} from '#lib/api/playlists.ts';
import {
  fetchPushConfig,
  removePushDevice,
  removePushSubscription,
  savePushDevice,
  savePushSubscription,
  type PushConfig,
  type PushDevice
} from '#lib/api/push.ts';
import {
  fetchSettings,
  type SettingsDownloadsView,
  type SettingsLyricsTranscriptionView,
  type SettingsLyricsTranslationView,
  type SettingsPathsView,
  type SettingsProvidersView,
  type SettingsQualityGradingView,
  type SettingsResponse,
  type SettingsSpotifyView
} from '#lib/api/settings.ts';
import {
  albumKeyForSong,
  artistLabelForSong,
  buildArtistGroups,
  currentGrantors,
  discreteArtistsForSong,
  electFolderCovers,
  fetchAlbums,
  fetchAlbumsIfChanged,
  fetchSongsIfChanged,
  formatEnrichmentStatusLabel,
  hasMusicVideo,
  hydrateAlbums,
  isAddedByLink,
  isLocalFile,
  isSpotifyLiked,
  likeSong,
  mapEnrichmentStatus,
  resetFolderCovers,
  resetGrantors,
  rowCoverFallbackForSong,
  rowCoverUrlForSong,
  songAddedIso,
  songAddedTime,
  songLikedTime,
  sortAlbumsByLastPlayed,
  spotifyAddedTime,
  unlikeSong,
  UNKNOWN_GROUP,
  type AlbumQuery,
  type AlbumSummary,
  type AlbumSummaryDto,
  type ApiSong,
  type Grantor,
  type GroupSummary,
  type NormalizedEnrichmentStatus,
  type OriginalTags,
  type ReleaseClassification,
  type ReviewQueueSong,
  type SongAcquisitionIntent,
  type SongOriginKind,
  type SongOriginSource,
  type SongsResponse
} from '#lib/api/songs.ts';
import { fetchLatestVersion, getVersion, type LatestVersionInfo } from '#lib/api/version.ts';

export {
  addPlaylistSongs,
  albumKeyForSong,
  ApiError,
  artistLabelForSong,
  buildArtistGroups,
  cancelJob,
  catalogFullUrl,
  CHAT_STREAM_URL,
  coverThumbUrl,
  coverUrlForSong,
  createPlaylist,
  currentGrantors,
  deletePlaylist,
  discreteArtistsForSong,
  electFolderCovers,
  fetchAlbums,
  fetchAlbumsIfChanged,
  fetchChatConversations,
  fetchChatShareContext,
  fetchCurrentUser,
  fetchInboxDecisionCounts,
  fetchInboxNameCounts,
  fetchLatestVersion,
  fetchLibraryAvailability,
  fetchOverview,
  fetchPlayback,
  fetchPlaylists,
  fetchPushConfig,
  fetchQualityProgress,
  fetchSettings,
  fetchSongsIfChanged,
  fetchStorageUsage,
  formatEnrichmentStatusLabel,
  getSongCoverUrl,
  getSongStreamUrl,
  getSongVideoStreamUrl,
  getVersion,
  hasMusicVideo,
  hydrateAlbums,
  importPlaylist,
  isAddedByLink,
  isLocalFile,
  isOwnCoverUrl,
  isPermissionError,
  isSpotifyLiked,
  knownErrorMessage,
  likeSong,
  loginWithPasskey,
  mapEnrichmentStatus,
  markChatRead,
  nextStreamBackoff,
  openChatStream,
  openPlaybackStream,
  openProgressStream,
  PasskeyRefusedError,
  pauseStep,
  PLAYBACK_STREAM_MAX_BACKOFF_MS,
  PLAYBACK_STREAM_MIN_BACKOFF_MS,
  playbackStreamUrl,
  refreshStorageUsage,
  removePlaylistSong,
  removePushDevice,
  removePushSubscription,
  reorderPlaylistSongs,
  reportPlaybackState,
  requestMagicLink,
  resetFolderCovers,
  resetGrantors,
  resumeStep,
  rowCoverFallbackForSong,
  rowCoverUrlForSong,
  savePushDevice,
  savePushSubscription,
  sendPlaybackCommand,
  songAddedIso,
  songAddedTime,
  songLikedTime,
  sortAlbumsByLastPlayed,
  spotifyAddedTime,
  toPlayerSong,
  UNKNOWN_GROUP,
  UnknownPasskeyError,
  unlikeSong,
  updatePlaylist,
  type AlbumQuery,
  type AlbumSummary,
  type AlbumSummaryDto,
  type ApiErrorDiagnostics,
  type ApiOverview,
  type ApiOverviewActivity,
  type ApiOverviewEnrichment,
  type ApiOverviewScan,
  type ApiSong,
  type AuthMe,
  type AuthRole,
  type ChatConversation,
  type ChatDraft,
  type ChatLink,
  type ChatMessage,
  type ChatMessageKind,
  type ChatMessagePage,
  type ChatPerson,
  type ChatShare,
  type ChatStreamHandlers,
  type Grantor,
  type GroupSummary,
  type InboxDecisionCounts,
  type InboxNameCounts,
  type LatestVersionInfo,
  type LibraryAvailability,
  type LibraryPlaylist,
  type NormalizedEnrichmentStatus,
  type OriginalTags,
  type PipelineStep,
  type PlaybackStreamDevice,
  type PlaybackStreamHandlers,
  type PlaylistImportMatchedTrack,
  type PlaylistImportMatchReason,
  type PlaylistImportPreview,
  type PlaylistImportUnmatchedEntry,
  type PlaylistSongsResult,
  type PlaylistSource,
  type PlaylistSourceType,
  type PlaylistsResponse,
  type ProgressSnapshot,
  type PushConfig,
  type PushDevice,
  type QualityProgress,
  type ReconnectingEventSourceOptions,
  type ReleaseClassification,
  type RequestLinkResult,
  type Revalidated,
  type ReviewQueueSong,
  type SettingsDownloadsView,
  type SettingsLyricsTranscriptionView,
  type SettingsLyricsTranslationView,
  type SettingsPathsView,
  type SettingsProvidersView,
  type SettingsQualityGradingView,
  type SettingsResponse,
  type SettingsSpotifyView,
  type SongAcquisitionIntent,
  type SongOriginKind,
  type SongOriginSource,
  type StepSnapshot,
  type StorageBucket,
  type StorageCategoryKey,
  type StorageOriginKey,
  type StorageRoot,
  type StorageUsageResponse,
  type StorageUsageSnapshot,
  type StorageVolume
};

export interface ApiStats {
  tracks?: {
    total?: number;
    deleted?: number;
  };
  storage?: {
    totalBytes?: number;
    totalGiB?: number;
  };
}

/** Sort albums newest-first by their `addedAtUtc`. Returns a new array. */
export function sortAlbumsByRecency(albums: AlbumSummary[]): AlbumSummary[] {
  return sortAlbums(albums, 'recent');
}

function byArtistThenTitle(a: AlbumSummary, b: AlbumSummary): number {
  const artistCmp = a.artist.localeCompare(b.artist);
  return artistCmp !== 0 ? artistCmp : a.title.localeCompare(b.title);
}

/** How the album grid is ordered. */
export type AlbumSortKey = 'recent' | 'artist' | 'title' | 'year' | 'played';

export const ALBUM_SORT_OPTIONS: { key: AlbumSortKey; label: string }[] = [
  { key: 'recent', label: 'Recently added' },
  { key: 'artist', label: 'Artist A–Z' },
  { key: 'title', label: 'Album title' },
  { key: 'year', label: 'Year (newest)' },
  { key: 'played', label: 'Most played' }
];

export function isAlbumSortKey(value: string | null | undefined): value is AlbumSortKey {
  return ALBUM_SORT_OPTIONS.some((o) => o.key === value);
}

/**
 * Order albums for the grid. Every comparator falls back to artist-then-title so albums that tie
 * (no play count, no year, same day added) keep a stable, alphabetical order instead of the
 * arbitrary one the grouping map happened to produce.
 */
export function sortAlbums(albums: AlbumSummary[], key: AlbumSortKey): AlbumSummary[] {
  if (key === 'recent') {
    // The default sort, and the one a ten-thousand-song library pays for most often: parsing
    // `addedAtUtc` from inside the comparator re-parses it on every one of a sort's ~n·log n
    // comparisons. Precompute it once per album instead; the tie-break stays on the items
    // themselves, since artist/title comparisons are cheap already.
    const withAdded = albums.map((album) => ({
      album,
      added: album.addedAtUtc ? Date.parse(album.addedAtUtc) : 0
    }));
    withAdded.sort((a, b) => b.added - a.added || byArtistThenTitle(a.album, b.album));
    return withAdded.map((a) => a.album);
  }
  const compare: Record<
    Exclude<AlbumSortKey, 'recent'>,
    (a: AlbumSummary, b: AlbumSummary) => number
  > = {
    artist: () => 0,
    title: (a, b) => a.title.localeCompare(b.title),
    year: (a, b) => (b.year ?? 0) - (a.year ?? 0),
    played: (a, b) => b.playCount - a.playCount
  };
  const primary = compare[key];
  return [...albums].sort((a, b) => primary(a, b) || byArtistThenTitle(a, b));
}

// ── Overview shelf ordering ──────────────────────────────────────────────────
// LibraryOverviewV2's shelves used to call their key function from inside the sort comparator —
// hashing a ~100-character key or parsing a date on every one of a comparator's ~n·log n calls,
// when the key is really a property of the item, computed once. These decorate (map to item +
// key), sort on the key, then undecorate; `Array.prototype.sort` is stable, so the order is
// exactly what calling the key function from the comparator gave, just without redoing the work.

/**
 * Shared 32-bit Murmur3-finalized djb2 hash used by {@link seededOrder} and
 * {@link topKSeededOrder}.
 */
function seededHash(s: string): number {
  let h = 5381;
  for (let i = 0; i < s.length; i++) h = ((h << 5) + h + s.charCodeAt(i)) >>> 0;
  h = Math.imul(h ^ (h >>> 16), 0x85ebca6b) >>> 0;
  h = Math.imul(h ^ (h >>> 13), 0xc2b2ae35) >>> 0;
  return (h ^ (h >>> 16)) >>> 0;
}

/**
 * A seeded "random" order that stays stable across silent background refetches and back
 * navigations: hashing the seed before each item's key and running a 32-bit Murmur3 finalizer
 * ensures consecutive seeds (such as adjacent calendar days) and prefix-sharing keys produce
 * independent shuffles while staying deterministic for the same seed.
 */
export function seededOrder<T>(items: readonly T[], keyOf: (item: T) => string, seed: string): T[] {
  return items
    .map((item) => ({ item, k: seededHash(`${seed}\0${keyOf(item)}`) }))
    .sort((a, b) => a.k - b.k)
    .map((d) => d.item);
}

/**
 * Bounded top-K equivalent of `seededOrder(items, keyOf, seed).slice(0, limit)`.
 * Preserves exact hash order and stable tie-breaking (earlier input index wins) in O(N) average
 * time without allocating or sorting the full array.
 */
export function topKSeededOrder<T>(
  items: readonly T[],
  keyOf: (item: T) => string,
  seed: string,
  limit: number
): T[] {
  if (limit <= 0 || items.length === 0) return [];
  const top: { item: T; k: number }[] = [];
  for (let i = 0; i < items.length; i++) {
    const item = items[i];
    const k = seededHash(`${seed}\0${keyOf(item)}`);
    if (top.length === limit && k >= top[limit - 1].k) continue;
    let pos = top.length;
    while (pos > 0 && k < top[pos - 1].k) pos--;
    if (top.length < limit) {
      top.splice(pos, 0, { item, k });
    } else {
      for (let j = limit - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = { item, k };
    }
  }
  return top.map((d) => d.item);
}

/**
 * Bounded top-K equivalent of `sortAlbumsByRecency(albums.filter(predicate)).slice(0, limit)`.
 * Preserves exact `addedAtUtc` descending order, artist-then-title tie-breaking, and input-order
 * stability without sorting the entire album list.
 */
export function topAlbumsByRecency(
  albums: readonly AlbumSummary[],
  limit: number,
  predicate?: (album: AlbumSummary) => boolean
): AlbumSummary[] {
  if (limit <= 0 || albums.length === 0) return [];
  const top: { album: AlbumSummary; added: number }[] = [];
  const compare = (
    a: { album: AlbumSummary; added: number },
    b: { album: AlbumSummary; added: number }
  ): number => b.added - a.added || byArtistThenTitle(a.album, b.album);

  for (let i = 0; i < albums.length; i++) {
    const album = albums[i];
    if (predicate && !predicate(album)) continue;
    const added = album.addedAtUtc ? Date.parse(album.addedAtUtc) : 0;
    if (top.length === limit) {
      const worst = top[limit - 1];
      if (added < worst.added) continue;
      if (added === worst.added && byArtistThenTitle(album, worst.album) >= 0) continue;
      if (Number.isNaN(added) && compare({ album, added }, worst) >= 0) continue;
    }
    const entry = { album, added };
    let pos = top.length;
    while (pos > 0 && compare(entry, top[pos - 1]) < 0) pos--;
    if (top.length < limit) {
      top.splice(pos, 0, entry);
    } else {
      for (let j = limit - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = entry;
    }
  }
  return top.map((d) => d.album);
}

type SongLikedAtReader = (song: ApiSong) => string | null | undefined;

/**
 * Server-fetched liked timestamp reader for building base shelf indexes before live
 * `likeOverrides` are layered on top.
 */
export const baseSongLikedAt: SongLikedAtReader = (song) => song.likedAtUtc;

/**
 * Returns up to `limit` liked songs ordered by most recently liked first,
 * preserving exact descending timestamp order and input-order stability on ties.
 */
export function topSongsByRecentlyLiked(
  songs: readonly ApiSong[],
  limit: number,
  likedAtOf: (song: ApiSong) => string | null | undefined = (song) => song.likedAtUtc
): ApiSong[] {
  if (limit <= 0 || songs.length === 0) return [];
  const top: { song: ApiSong; at: number }[] = [];
  for (let i = 0; i < songs.length; i++) {
    const song = songs[i];
    const likedAt = likedAtOf(song);
    if (!likedAt) continue;
    const at = Date.parse(likedAt);
    if (top.length === limit && !(at > top[limit - 1].at)) continue;
    let pos = top.length;
    while (pos > 0 && at > top[pos - 1].at) pos--;
    if (top.length < limit) {
      top.splice(pos, 0, { song, at });
    } else {
      for (let j = limit - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = { song, at };
    }
  }
  return top.map((d) => d.song);
}

/** Lightweight artist summary used by the command palette (skips album sets, sizes, and covers). */
export interface PaletteArtistSummary {
  /** URL param value: first-seen artist name, matching {@link buildArtistGroups}. */
  key: string;
  /** Display text. */
  label: string;
  trackCount: number;
}

const artistLabelCollator = new Intl.Collator();

/**
 * Accumulate `songs[start..end)` into an artist-summary map keyed by lowercased label.
 * Used for incremental idle-slice pre-warming in the command palette.
 */
export function accumulatePaletteArtistSummaries(
  songs: readonly ApiSong[],
  map: Map<string, PaletteArtistSummary>,
  start = 0,
  end = songs.length
): void {
  const limit = Math.min(end, songs.length);
  for (let i = start; i < limit; i++) {
    for (const label of discreteArtistsForSong(songs[i])) {
      const key = label.toLowerCase();
      let entry = map.get(key);
      if (!entry) {
        entry = { key: label, label, trackCount: 0 };
        map.set(key, entry);
      }
      entry.trackCount += 1;
    }
  }
}

/** Finalize and sort an accumulated artist-summary map using the shared {@link Intl.Collator}. */
export function finalizePaletteArtistSummaries(
  map: Map<string, PaletteArtistSummary>
): PaletteArtistSummary[] {
  return Array.from(map.values()).sort((a, b) => artistLabelCollator.compare(a.label, b.label));
}

export async function fetchStats(): Promise<ApiStats> {
  return requestJson<ApiStats>('/stats');
}

// ── Stats overview (the /stats page) ────────────────────────────────────────
export interface InsightFunnelStage {
  stage: string;
  count: number;
  pct: number;
}
export interface InsightLabelCount {
  status: string;
  count: number;
}
export interface InsightCoverage {
  count: number;
  pct: number;
}
export interface LibraryInsights {
  generatedAtUtc: string;
  source: { indexed: number; inLibrary: number; inLibraryPct: number; notYetBuilt: number };
  funnel: InsightFunnelStage[];
  covers: {
    albumCoversAdded: number;
    builtWithCover: number;
    builtTracks: number;
    coveragePct: number;
  };
  lyrics: {
    added: number;
    builtWithLyrics: number;
    builtTracks: number;
    coveragePct: number;
    instrumental: number;
    notFound: number;
    breakdown: InsightLabelCount[];
  };
  wishlist: {
    liked: { total: number; downloaded: number; inLibrary: number; skippedOwned: number };
    all: { total: number; downloaded: number; inLibrary: number };
    sources: number;
    funnel: InsightFunnelStage[];
    statusBreakdown: InsightLabelCount[];
  };
  totals: {
    builtTracks: number;
    totalHours: number;
    totalGiB: number;
    distinctArtists: number;
    distinctAlbums: number;
    duplicates: number;
    oldestIndexedUtc: string | null;
    newestIndexedUtc: string | null;
    byFormat: { format: string; count: number }[];
  };
  top: {
    artists: { name: string; tracks: number }[];
    albums: { album: string; artist: string; tracks: number }[];
  };
  quality: {
    enrichment: InsightLabelCount[];
    confidence: { bucket: string; count: number }[];
    byProvider: { provider: string; total: number; matched: number }[];
    manualApprovals: number;
    coverage: {
      fingerprint: InsightCoverage;
      musicBrainz: InsightCoverage;
      spotify: InsightCoverage;
      isrc: InsightCoverage;
    };
  };
}

export async function fetchInsights(): Promise<LibraryInsights> {
  return requestJson<LibraryInsights>('/insights');
}

export interface DirectoryMatchNode {
  /** Folder name (the source library root for the top node). */
  name: string;
  /** Path relative to the source library root ("" for the root). */
  path: string;
  total: number;
  matched: number;
  needsReview: number;
  pending: number;
  failed: number;
  done: number;
  notMatched: number;
  matchedPct: number;
  /** Files that live directly in this folder (not nested in sub-folders). */
  directFileCount: number;
  /** Sum of file sizes rolled up from every song beneath this node. */
  sizeBytes: number;
  /** User-tagged "expected low" folder (leaks/unreleased) — pulled out of the work queue. */
  expectedLow: boolean;
  children: DirectoryMatchNode[];
}

export async function fetchDirectoryMatchTree(): Promise<DirectoryMatchNode> {
  return requestJson<DirectoryMatchNode>('/library/directory-tree');
}

/** Toggle the current user's "expected low" flag for one source-relative folder path. */
export async function setDirectoryExpectedLow(
  path: string,
  expectedLow: boolean
): Promise<{ path: string; expectedLow: boolean }> {
  return requestJson<{ path: string; expectedLow: boolean }>('/library/directory-preferences', {
    method: 'POST',
    body: JSON.stringify({ path, expectedLow })
  });
}

/** Per-file state surfaced in the folder drill-down (mirrors the backend DeriveFileState). */
export type SourceFileState = 'written' | 'matched' | 'review' | 'failed' | 'queued';

export interface SourceFile {
  id: number;
  fileName: string;
  extension?: string | null;
  fileSizeBytes: number;
  enrichmentStatus: string;
  libraryBuildStatus: string;
  matchConfidence?: number | null;
  destinationPath?: string | null;
  state: SourceFileState;
}

interface DirectoryFilesResponse {
  path: string;
  count: number;
  files: SourceFile[];
}

/** Lists the songs that live directly inside a single source folder (lazy drill-down). */
export async function fetchFolderFiles(path: string): Promise<SourceFile[]> {
  const result = await requestJson<DirectoryFilesResponse>(
    `/library/directory-tree/files?path=${encodeURIComponent(path)}`
  );
  return result.files ?? [];
}

/**
 * What to play once the queue runs dry — ids ordered by similarity to `seedSongId`.
 *
 * The ranking lives on the server (`MusicHoarder.Api/Library/RadioRanker.cs`) rather than here,
 * for the same reason album grouping moved: a rule implemented in two clients becomes two rules that
 * drift.
 * Ids only — the caller already holds every row from {@link fetchSongsIfChanged} and joins against it.
 */
export async function fetchRadio(
  seedSongId: number,
  exclude: number[] = [],
  limit = 20
): Promise<number[]> {
  const params = new URLSearchParams({ seedSongId: String(seedSongId), limit: String(limit) });
  if (exclude.length > 0) params.set('exclude', exclude.join(','));
  const result = await requestJson<{ songIds?: number[] }>(`/api/radio?${params}`);
  return result.songIds ?? [];
}

// ── Canonical album tracklist (multi-provider, reconciled; full-album view) ─────

/** One reconciled canonical track. `ownedSongId` is null when the user is missing it. */
export interface CanonicalTrack {
  /** Canonical track id — the handle for {@link acquireCanonicalTrack}. */
  id?: number | null;
  discNumber: number;
  trackNumber: number;
  title: string | null;
  durationMs: number | null;
  musicBrainzRecordingId: string | null;
  /** Provider names that corroborate this track (e.g. ["MusicBrainzWeb","Deezer"]). */
  corroboratingProviders: string[];
  corroborationCount: number;
  /** True when not every winning-cluster provider backs this track (bonus / disputed). */
  isContested: boolean;
  /** The owned ApiSong.id matched to this canonical track, or null if missing. */
  ownedSongId: number | null;
}

/** One provider that contributed a tracklist for this album. */
export interface AlbumSource {
  provider: string;
  albumId: string | null;
  trackCount: number;
  /** Whether this source won the reconciliation cluster (vs. a different edition). */
  inWinningCluster: boolean;
}

/** Whether an album is matched to a provider album, only in the local library, or not yet checked. */
export type AlbumLinkStatus = 'linked' | 'localOnly' | 'pending';

/** The reconciled canonical tracklist for an album plus how much of it the user owns. */
export interface AlbumTracklist {
  artist: string | null;
  album: string | null;
  year: number | null;
  coverArtUrl: string | null;
  /** Consensus track count among the agreeing providers. */
  resolvedTrackCount: number;
  /** True when the providers disagree on the album's length. */
  trackCountContested: boolean;
  /** Canonical tracks the user owns. */
  ownedCount: number;
  /** Canonical track count (= `tracks.length`). */
  totalCount: number;
  sources: AlbumSource[];
  tracks: CanonicalTrack[];
}

/** Human-friendly provider labels for the reconciliation source names returned by the API. */
export const PROVIDER_LABELS: Record<string, string> = {
  MusicBrainzWeb: 'MusicBrainz',
  SpotifyAPI: 'Spotify',
  Deezer: 'Deezer',
  AppleMusic: 'Apple Music'
};

export function prettyProvider(provider: string): string {
  return PROVIDER_LABELS[provider] ?? provider;
}

/**
 * Everything the album detail page renders, in one payload: the album's link status, its reconciled
 * canonical tracklist (when linked), and the latest AI reconciliation grade. Fetched once on
 * navigation so the grade and missing-track info reveal together instead of popping in separately.
 */
export interface AlbumDetailResult {
  status: AlbumLinkStatus;
  /** Present only when `status === "linked"`. */
  tracklist: AlbumTracklist | null;
  /** Latest reconciliation grade; `{ graded: false }` when unlinked or never graded. */
  grade: AlbumQualityGradeView;
}

/**
 * Fetches the combined album detail (link status + tracklist + grade) by artist + album. A
 * non-`linked` status means the owned-only view should be shown.
 */
export async function fetchAlbumDetail(
  artist: string,
  album: string,
  year?: number | null,
  folder?: string | null
): Promise<AlbumDetailResult> {
  const params = new URLSearchParams({ artist, album });
  // Scope to one destination folder so an album name split across releases shows only this card's
  // release (e.g. a bootleg sharing the name reads as local-only instead of "missing 14 tracks").
  if (year != null) params.set('year', String(year));
  // For built albums the folder is the exact display unit: the backend then matches owned tracks
  // against its direct children only, so unbuilt duplicates can't produce false MISSING rows.
  if (folder) params.set('folder', folder);
  const response = await fetch(`${API_PREFIX}/api/albums/detail?${params.toString()}`, {
    cache: 'no-store'
  });
  if (response.status === 404)
    return { status: 'pending', tracklist: null, grade: { graded: false } };
  await throwIfFailed('/api/albums/detail', response);
  const body = (await response.json()) as {
    status: AlbumLinkStatus;
    tracklist: AlbumTracklist | null;
    grade: AlbumQualityGradeView | null;
  };
  return {
    status: body.status,
    tracklist: body.tracklist ?? null,
    grade: body.grade ?? { graded: false }
  };
}

/** Per-album link status for the library grid badges. */
export interface AlbumStatusInfo {
  status: AlbumLinkStatus;
  providers: string[];
  /** Latest album-reconciliation AI verdict, when graded (drives the "Wrong" red dot). */
  verdict?: QualityVerdict | null;
}

/**
 * Batch link-status for a list of albums. Returns a map keyed by `${artist}::${album}` lowercased
 * (matches {@link AlbumSummary.key}) so callers can look up each card's badge.
 */
export async function fetchAlbumCanonicalStatuses(
  albums: { artist: string; album: string }[]
): Promise<Map<string, AlbumStatusInfo>> {
  const map = new Map<string, AlbumStatusInfo>();
  if (albums.length === 0) return map;
  const results = await requestJson<
    {
      artist: string;
      album: string;
      status: AlbumLinkStatus;
      providers: string[];
      verdict?: QualityVerdict | null;
    }[]
  >('/api/albums/canonical-status', { method: 'POST', body: JSON.stringify({ albums }) });
  for (const r of results ?? []) {
    map.set(`${r.artist.toLowerCase()}::${r.album.toLowerCase()}`, {
      status: r.status,
      providers: r.providers ?? [],
      verdict: r.verdict ?? null
    });
  }
  return map;
}

// ── Album provenance timeline ────────────────────────────────────────────────────

/** One server-assembled event on the album provenance timeline. */
export interface AlbumTimelineApiEvent {
  key: string;
  timeUtc: string;
  /** SCAN | METADATA | CANONICAL | AI GRADE | WRITE | CONSOLIDATE | RENAME | YEAR FIX | COVER | APPROVED */
  stage: string;
  /** ok | warn | err | info | neutral — matches the track timeline's TimelineTint. */
  tint: string;
  /** EnrichmentProvider enum name, or the grading model name for AI GRADE events. */
  provider?: string | null;
  /** Confidence / grade score chip (0–100). */
  pct?: number | null;
  description: string;
  /** Rollup counts: e.g. tracks matched / total tracks in the album. */
  matchedCount?: number | null;
  totalCount?: number | null;
  /** Rollup span — first/last underlying per-track timestamp. */
  firstAtUtc?: string | null;
  lastAtUtc?: string | null;
}

export interface AlbumTimelineResponse {
  trackCount: number;
  events: AlbumTimelineApiEvent[];
}

/** Chronological provenance timeline for an album (discovery → providers → canonical → writes). */
export async function fetchAlbumTimeline(
  artist: string,
  album: string
): Promise<AlbumTimelineResponse> {
  const qs = new URLSearchParams({ artist, album }).toString();
  return requestJson<AlbumTimelineResponse>(`/api/albums/timeline?${qs}`);
}

// ── Provenance: why a track is in the library ─────────────────────────────────

export type ProvenanceReason =
  | 'LocalFile'
  | 'SpotifyLiked'
  | 'SpotifyPlaylist'
  | 'DeezerPlaylist'
  | 'YouTubePlaylist'
  | 'Link'
  | 'Synced'
  | 'Downloaded'
  | 'AlbumFill'
  | 'ArtistRequest'
  | 'FollowedArtist';

export interface ProvenanceTrack {
  songId: number;
  title: string;
  /** When the reason happened — liked on Spotify, found by a scan, arrived here. */
  atUtc?: string | null;
  /** What `atUtc` is: "Liked", "Added to the playlist", "Found", "Synced", "Arrived". */
  atLabel: string;
}

/** An owned track album completion started from — with that track's own reason. */
export interface ProvenanceSeed {
  songId: number;
  title: string;
  album?: string | null;
  reason: ProvenanceReason;
  label: string;
  atUtc?: string | null;
  atLabel: string;
  /** Deleted since — still the reason the fill happened. */
  isDeleted: boolean;
}

export interface ProvenanceFill {
  /** The album completion was filling in (can differ from the album the tracks ended up under). */
  album?: string | null;
  artist?: string | null;
  queuedAtUtc?: string | null;
  seeds: ProvenanceSeed[];
  /** Every seed found; `seeds` holds the first few. */
  seedCount: number;
}

export interface ProvenanceGroup {
  reason: ProvenanceReason;
  label: string;
  explanation: string;
  tracks: ProvenanceTrack[];
  /** Album fill only, and only while its wishlist link survives. */
  fill?: ProvenanceFill | null;
}

/**
 * How a set of songs got into the library. The text is the server's, as in the History feed, so the
 * two clients explain it the same way. Empty for songs you do not own (a grantor's are never
 * explained — their pipeline is theirs).
 */
export interface SongProvenance {
  /** One line for an album header: "Liked on Spotify · 16 filled in". */
  summary: string | null;
  primaryReason: ProvenanceReason | null;
  groups: ProvenanceGroup[];
}

export async function fetchSongProvenance(songIds: number[]): Promise<SongProvenance> {
  const qs = new URLSearchParams({ ids: songIds.join(',') }).toString();
  return requestJson<SongProvenance>(`/api/songs/provenance?${qs}`);
}

// ── Album reconciliation grading (AI: is the linked album the correct one?) ─────

/** Latest reconciliation grade for one album. */
export interface AlbumQualityGradeView {
  graded: boolean;
  canonicalAlbumId?: number;
  score?: number;
  verdict?: QualityVerdict;
  summary?: string | null;
  issues?: QualityIssue[];
  ownedTrackCount?: number;
  canonicalTrackCount?: number;
  gradedAtUtc?: string;
  historyCount?: number;
}

/** One graded album row for the album-quality workbench. */
export interface AlbumQualityRow {
  canonicalAlbumId: number;
  artist?: string | null;
  album?: string | null;
  year?: number | null;
  score: number;
  verdict: QualityVerdict;
  summary?: string | null;
  issues: QualityIssue[];
  ownedTrackCount: number;
  canonicalTrackCount: number;
  gradedAtUtc: string;
  isOutdated?: boolean;
}

export interface AlbumQualityOverview {
  gradeableTotal: number;
  coverage: number;
  library: QualityRollupView;
  wrongCount: number;
  outdatedCount: number;
  worstOffenders: AlbumQualityRow[];
}

export interface AlbumGradeResult {
  outcome: string;
  verdict?: QualityVerdict | null;
  score?: number | null;
  summary?: string | null;
  issues?: QualityIssue[];
  gradedAtUtc?: string | null;
}

export async function gradeAlbum(artist: string, album: string): Promise<AlbumGradeResult> {
  const qs = new URLSearchParams({ artist, album }).toString();
  return requestJson<AlbumGradeResult>(`/api/albums/quality/grade?${qs}`, { method: 'POST' });
}

export async function fetchAlbumQualityOverview(): Promise<AlbumQualityOverview> {
  return requestJson<AlbumQualityOverview>('/api/albums/quality/overview');
}

export async function gradeAllAlbums(): Promise<{ enqueued: number }> {
  return requestJson<{ enqueued: number }>('/api/albums/quality/grade-all', { method: 'POST' });
}

export async function gradeOutdatedAlbums(): Promise<{ enqueued: number }> {
  return requestJson<{ enqueued: number }>('/api/albums/quality/grade-outdated', {
    method: 'POST'
  });
}

export async function fetchAlbumQualityProgress(): Promise<QualityProgress> {
  return requestJson<QualityProgress>('/api/albums/quality/progress');
}

// ---------------------------------------------------------------- clean edits (admin)
// Built songs checked against the free previews of the explicit and the clean edition of the same
// song. See MusicHoarder.Api/CleanEdits.

export type CleanEditVerdict =
  | 'explicit'
  | 'cleanMaster'
  | 'mutedWords'
  | 'inconclusive'
  | 'noCleanEdition'
  | 'noReference'
  | 'failed';

export interface CleanEditReference {
  edition: 'explicit' | 'clean';
  id: string;
  correlation: number;
}

/** The latest automatic search for a found song's explicit version. */
export interface ExplicitVersionSearch {
  /** `waiting` is due for a search; `ownFile` was not downloaded by the app, so it is never replaced. */
  state: 'waiting' | 'searching' | 'replacing' | 'retrying' | 'notFound' | 'ownFile';
  detail?: string | null;
  triedAtUtc?: string | null;
}

export interface CleanEditItem {
  songId: number;
  artist?: string | null;
  title?: string | null;
  album?: string | null;
  verdict: CleanEditVerdict;
  margin?: number | null;
  editedSeconds?: number | null;
  references: CleanEditReference[];
  mutedAtSeconds: number[];
  checkedAtUtc: string;
  /** Absent when automatic replacement is switched off. */
  explicitVersion?: ExplicitVersionSearch | null;
}

export interface CleanEditList {
  counts: Record<CleanEditVerdict, number>;
  /** Built songs that can be checked. */
  eligible: number;
  /** Songs found clean or muted, over every page. */
  foundTotal: number;
  items: CleanEditItem[];
}

export interface CleanEditProgress {
  running: boolean;
  stopping: boolean;
  total: number;
  processed: number;
  checked: number;
  skipped: number;
  failed: number;
  current?: string | null;
  stoppedReason?: string | null;
  startedAtUtc?: string | null;
  completedAtUtc?: string | null;
}

export async function fetchCleanEdits(limit?: number, offset?: number): Promise<CleanEditList> {
  const qs = new URLSearchParams();
  if (limit !== undefined) qs.set('limit', String(limit));
  if (offset !== undefined) qs.set('offset', String(offset));
  const query = qs.toString();
  return requestJson<CleanEditList>(`/api/clean-edits${query ? `?${query}` : ''}`);
}

export async function startCleanEditCheck(): Promise<CleanEditProgress> {
  return requestJson<CleanEditProgress>('/api/clean-edits/check', { method: 'POST' });
}

export async function stopCleanEditCheck(): Promise<CleanEditProgress> {
  return requestJson<CleanEditProgress>('/api/clean-edits/stop', { method: 'POST' });
}

export async function fetchCleanEditProgress(): Promise<CleanEditProgress> {
  return requestJson<CleanEditProgress>('/api/clean-edits/progress');
}

// ---------------------------------------------------------------- grader trial (admin)
// The chat grader against decision models (Jev) on the same dossiers. Nothing here changes a
// song's or album's grade; see MusicHoarder.Api/Quality/Jev.

export type GraderTrialKind = 'song' | 'album';

export interface GraderTrialStatus {
  enabled: boolean;
  configured: boolean;
  models: string[];
  primaryModel: string | null;
  incumbentModel: string;
  shadowSampleRate: number;
  gradeAlbums: boolean;
  maxStateBytes: number;
  songQuestionVersion: number;
  albumQuestionVersion: number;
}

export interface GraderTrialArmSummary {
  arm: string;
  model: string;
  isIncumbent: boolean;
  answers: number;
  errors: number;
  noGradeRate: number;
  latencyP50Ms: number | null;
  latencyP95Ms: number | null;
  averageAttempts: number | null;
  costKnown: number;
  costPerSubjectUsd: number | null;
  costPer1000Usd: number | null;
  averageInputTokens: number | null;
  averageOutputTokens: number | null;
  coverage: {
    requests: number;
    fitWithoutShedding: number;
    fitAfterShedding: number;
    averageStateBytes: number;
    maxStateBytes: number;
  } | null;
  stability: { pairs: number; flips: number; flipRate: number | null };
}

export interface GraderTrialQuality {
  labelled: number;
  labelledWrong: number;
  precision: number | null;
  recall: number | null;
  unsupportedLabelled: number;
  unsupportedRecall: number | null;
  brier: number | null;
  calibration: {
    from: number;
    to: number;
    count: number;
    meanPredicted: number | null;
    observed: number | null;
  }[];
}

export type GraderTrialCheckStatus = 'pass' | 'fail' | 'insufficient';

export interface GraderTrialComparison {
  arm: string;
  model: string;
  pairs: number;
  /** Rows: incumbent verdict; columns: this model's verdict; both in the report's verdictOrder. */
  confusion: number[][];
  kappa: number | null;
  scoreMae: number | null;
  flagAgreement: number | null;
  disagreements: number;
  incumbent: GraderTrialQuality;
  challenger: GraderTrialQuality;
  checks: { name: string; status: GraderTrialCheckStatus; detail: string }[];
  recommendation: 'switch' | 'keep-incumbent' | 'need-more-data' | 'rerun-with-fewer-questions';
}

export interface GraderTrialReport {
  kind: string;
  generatedAtUtc: string;
  primaryModel: string | null;
  verdictOrder: QualityVerdict[];
  arms: GraderTrialArmSummary[];
  comparisons: GraderTrialComparison[];
  labels: {
    labelled: number;
    disagreements: number;
    disagreementsLabelled: number;
    agreements: number;
    agreementsLabelled: number;
  };
}

export interface GraderTrialAnswer {
  model: string;
  verdict: QualityVerdict | null;
  score: number | null;
  flagProbability: number | null;
  unsupportedIdentity: number | null;
  summary: string | null;
  issues: string[];
  latencyMs: number | null;
  costUsd: number | null;
}

export interface GraderTrialQueueItem {
  kind: string;
  subjectId: number;
  fingerprint: string;
  stratum: 'Disagreement' | 'Agreement';
  title: string | null;
  artist: string | null;
  album: string | null;
  fileName: string | null;
  incumbent: GraderTrialAnswer;
  challenger: GraderTrialAnswer;
}

export type GraderTrialLabelValue = 'right' | 'wrong' | 'unsure';

export interface GraderTrialPass {
  graded: number;
  failed: number;
  stale: number;
  backfilled: number;
  touched: number;
}

export async function fetchGraderTrialStatus(): Promise<GraderTrialStatus> {
  return requestJson<GraderTrialStatus>('/api/quality/trial/status');
}

export async function fetchGraderTrialReport(kind: GraderTrialKind): Promise<GraderTrialReport> {
  return requestJson<GraderTrialReport>(`/api/quality/trial/report?kind=${kind}`);
}

export async function fetchGraderTrialQueue(
  kind: GraderTrialKind,
  limit = 20
): Promise<GraderTrialQueueItem[]> {
  return requestJson<GraderTrialQueueItem[]>(
    `/api/quality/trial/labels/queue?kind=${kind}&limit=${limit}`
  );
}

export async function saveGraderTrialLabel(
  item: Pick<GraderTrialQueueItem, 'subjectId' | 'fingerprint'>,
  kind: GraderTrialKind,
  label: GraderTrialLabelValue,
  unsupportedIdentity: boolean
): Promise<void> {
  await requestJson<unknown>('/api/quality/trial/labels', {
    method: 'PUT',
    body: JSON.stringify({
      kind,
      subjectId: item.subjectId,
      fingerprint: item.fingerprint,
      label,
      unsupportedIdentity
    })
  });
}

/** Grades up to `limit` subjects with each decision model now, paired with their existing grades. */
export async function runGraderTrial(kind: GraderTrialKind, limit = 50): Promise<GraderTrialPass> {
  return requestJson<GraderTrialPass>(`/api/quality/trial/run?kind=${kind}&limit=${limit}`, {
    method: 'POST'
  });
}

/** Grades already-answered subjects again on the same input; `includeIncumbent` also re-asks the chat grader. */
export async function runGraderTrialStability(
  kind: GraderTrialKind,
  limit = 100,
  includeIncumbent = false
): Promise<GraderTrialPass> {
  return requestJson<GraderTrialPass>(
    `/api/quality/trial/stability?kind=${kind}&limit=${limit}&includeIncumbent=${includeIncumbent}`,
    { method: 'POST' }
  );
}

/** Same-origin URL of the trial's CSV export (a plain link downloads it). */
export function graderTrialCsvUrl(kind: GraderTrialKind): string {
  return `${API_PREFIX}/api/quality/trial/export.csv?kind=${kind}`;
}

async function copyJsonToClipboard(path: string): Promise<void> {
  const textPromise = requestJson<unknown>(path).then((data) => JSON.stringify(data, null, 2));

  // Hand the clipboard a *promise* of the data so the write is initiated
  // synchronously inside the click's user-activation window. Awaiting the
  // fetch first lets focus/activation lapse, which throws "Document is not
  // focused" and can also stall. Fall back to writeText where ClipboardItem
  // promises aren't supported.
  if (typeof ClipboardItem !== 'undefined' && 'write' in navigator.clipboard) {
    const blob = textPromise.then((text) => new Blob([text], { type: 'text/plain' }));
    await navigator.clipboard.write([new ClipboardItem({ 'text/plain': blob })]);
  } else {
    await navigator.clipboard.writeText(await textPromise);
  }
}

/** Fetches one album's dossier + grade and copies the pretty-printed JSON to the clipboard. */
export async function copyAlbumDossier(artist: string, album: string): Promise<void> {
  const qs = new URLSearchParams({ artist, album }).toString();
  return copyJsonToClipboard(`/api/albums/quality/export?${qs}`);
}

export type EnrichmentTriggerResult =
  | { ok: true; jobId: string }
  | { ok: false; status: number; message: string };

// ── Enrichment controller API calls ──────────────────────────────────────────

async function triggerEnrichmentJob(path: string): Promise<EnrichmentTriggerResult> {
  const response = await fetch(`${API_PREFIX}${path}`, {
    method: 'POST',
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as Record<string, string>;
  if (response.ok) {
    return { ok: true, jobId: body.jobId ?? '' };
  }
  return {
    ok: false,
    status: response.status,
    message: body.message ?? `Request failed: ${response.status}`
  };
}

export async function triggerEnrichmentScan(): Promise<EnrichmentTriggerResult> {
  return triggerEnrichmentJob('/api/enrichment/scan');
}

export type RebuildAlbumResult =
  | { ok: true; requeued: number; jobId: string }
  | { ok: false; status: number; message: string };

/**
 * Re-queue an album's already-built tracks so the next build re-copies and re-tags their destination
 * files in place — without re-running enrichment. Used to apply the current tag-writing logic (e.g.
 * album-identity reconciliation) to files that were built before it existed.
 */
export async function rebuildAlbum(artist: string, album: string): Promise<RebuildAlbumResult> {
  const qs = new URLSearchParams({ artist, album }).toString();
  const response = await fetch(`${API_PREFIX}/api/enrichment/rebuild/album?${qs}`, {
    method: 'POST',
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as Record<string, unknown>;
  if (response.ok) {
    return { ok: true, requeued: Number(body.requeued ?? 0), jobId: String(body.jobId ?? '') };
  }
  return {
    ok: false,
    status: response.status,
    message: (body.message as string) ?? `Request failed: ${response.status}`
  };
}

export type PurgeStatus = 'idle' | 'running' | 'completed' | 'failed';
export type PurgeMode = 'post-fingerprint' | 'all';

export interface PurgeSnapshot {
  status: PurgeStatus;
  mode: PurgeMode | null;
  jobId: string | null;
  startedAt: string | null;
  completedAt: string | null;
  songsTotal: number;
  songsProcessed: number;
  filesTotal: number;
  filesDeleted: number;
  filesFailed: number;
  spotifyMatchesCleared: number;
  error: string | null;
}

export type PurgeStartResult =
  | { ok: true; jobId: string; mode: PurgeMode }
  | { ok: false; status: number; message: string };

async function startPurge(path: string, mode: PurgeMode): Promise<PurgeStartResult> {
  const response = await fetch(`${API_PREFIX}${path}`, {
    method: 'POST',
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as Record<string, unknown>;
  if (response.status === 202) {
    return { ok: true, jobId: String(body.jobId ?? ''), mode };
  }
  return {
    ok: false,
    status: response.status,
    message: (body.message as string) ?? `Request failed: ${response.status}`
  };
}

export async function purgePostFingerprint(): Promise<PurgeStartResult> {
  return startPurge('/api/enrichment/purge-post-fingerprint', 'post-fingerprint');
}

export async function purgeAll(): Promise<PurgeStartResult> {
  return startPurge('/api/enrichment/purge-all', 'all');
}

function toPurgeSnapshot(body: Record<string, unknown>): PurgeSnapshot {
  return {
    status: (body.status as PurgeStatus) ?? 'idle',
    mode: (body.mode as PurgeMode | null) ?? null,
    jobId: (body.jobId as string | null) ?? null,
    startedAt: (body.startedAt as string | null) ?? null,
    completedAt: (body.completedAt as string | null) ?? null,
    songsTotal: Number(body.songsTotal ?? 0),
    songsProcessed: Number(body.songsProcessed ?? 0),
    filesTotal: Number(body.filesTotal ?? 0),
    filesDeleted: Number(body.filesDeleted ?? 0),
    filesFailed: Number(body.filesFailed ?? 0),
    spotifyMatchesCleared: Number(body.spotifyMatchesCleared ?? 0),
    error: (body.error as string | null) ?? null
  };
}

export async function fetchPurgeStatus(): Promise<PurgeSnapshot> {
  const body = await requestJson<Record<string, unknown>>('/api/enrichment/purge-status');
  return toPurgeSnapshot(body);
}

// ── Staged-source release ────────────────────────────────────────────────────
// Downloads are indexed from the staging dir and copied into the library; the release deletes the
// staged copy once the library copy is verified. Own status endpoint (not a pipeline job).

export type StagedSourceReleaseStatus = 'idle' | 'running' | 'completed' | 'cancelled' | 'failed';

export interface StagedSourceReleasePreview {
  /** Built downloads that still hold a staged copy and are past the grace window. */
  eligible: number;
  eligibleBytes: number;
  /** Downloads whose staged copy is already gone. */
  released: number;
  releasedBytes: number;
  graceMinutes: number;
  /** Why the feature cannot run at all on this deployment (null when it can). */
  unavailableReason: string | null;
}

export interface StagedSourceReleaseSnapshot {
  status: StagedSourceReleaseStatus;
  mode: 'sweep' | 'manual' | null;
  jobId: string | null;
  startedAt: string | null;
  completedAt: string | null;
  candidates: number;
  released: number;
  alreadyMissing: number;
  skippedVerification: number;
  raced: number;
  failed: number;
  bytesReclaimed: number;
  error: string | null;
}

export type StagedSourceReleaseStartResult =
  | { ok: true; jobId: string }
  | { ok: false; status: number; message: string };

export async function fetchStagedSourcePreview(): Promise<StagedSourceReleasePreview> {
  const body = await requestJson<Record<string, unknown>>('/api/enrichment/staged-sources/preview');
  return {
    eligible: Number(body.eligible ?? 0),
    eligibleBytes: Number(body.eligibleBytes ?? 0),
    released: Number(body.released ?? 0),
    releasedBytes: Number(body.releasedBytes ?? 0),
    graceMinutes: Number(body.graceMinutes ?? 0),
    unavailableReason: (body.unavailableReason as string | null) ?? null
  };
}

export async function startStagedSourceRelease(): Promise<StagedSourceReleaseStartResult> {
  const response = await fetch(`${API_PREFIX}/api/enrichment/staged-sources/release`, {
    method: 'POST',
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as Record<string, unknown>;
  if (response.status === 202) {
    return { ok: true, jobId: String(body.jobId ?? '') };
  }
  return {
    ok: false,
    status: response.status,
    message: (body.message as string) ?? `Request failed: ${response.status}`
  };
}

function toStagedSourceReleaseSnapshot(body: Record<string, unknown>): StagedSourceReleaseSnapshot {
  return {
    status: (body.status as StagedSourceReleaseStatus) ?? 'idle',
    mode: (body.mode as 'sweep' | 'manual' | null) ?? null,
    jobId: (body.jobId as string | null) ?? null,
    startedAt: (body.startedAt as string | null) ?? null,
    completedAt: (body.completedAt as string | null) ?? null,
    candidates: Number(body.candidates ?? 0),
    released: Number(body.released ?? 0),
    alreadyMissing: Number(body.alreadyMissing ?? 0),
    skippedVerification: Number(body.skippedVerification ?? 0),
    raced: Number(body.raced ?? 0),
    failed: Number(body.failed ?? 0),
    bytesReclaimed: Number(body.bytesReclaimed ?? 0),
    error: (body.error as string | null) ?? null
  };
}

export async function fetchStagedSourceStatus(): Promise<StagedSourceReleaseSnapshot> {
  const body = await requestJson<Record<string, unknown>>('/api/enrichment/staged-sources/status');
  return toStagedSourceReleaseSnapshot(body);
}

export interface ResetEnrichmentResponse {
  id: number;
  fileName: string;
  enrichmentStatus: number;
  libraryBuildStatus: number;
  restoredOriginalMetadata: boolean;
  message: string;
}

/** Reset a song's enrichment and re-queue it. `force` also lifts a manual-approval lock, which the API otherwise refuses (422) to reset. */
export async function resetSongEnrichment(
  songId: number,
  restoreOriginalMetadata = true,
  force = false
): Promise<ResetEnrichmentResponse> {
  return requestJson<ResetEnrichmentResponse>(
    `/songs/${songId}/reset-enrichment?restoreOriginalMetadata=${restoreOriginalMetadata}&force=${force}`,
    { method: 'POST' }
  );
}

export interface ResetEnrichmentBatchResponse {
  resetCount: number;
  target: string;
  restoredOriginalMetadata: boolean;
  message: string;
}

/** Batch-reset songs by target ('failed' | 'needs-review' | 'matched' | 'all') and re-enqueue them. */
export async function resetEnrichmentBatch(
  target: 'failed' | 'needs-review' | 'matched' | 'all',
  restoreOriginalMetadata = true
): Promise<ResetEnrichmentBatchResponse> {
  return requestJson<ResetEnrichmentBatchResponse>('/enrichment/reset', {
    method: 'POST',
    body: JSON.stringify({ target, restoreOriginalMetadata })
  });
}

export interface StuckCounts {
  quarantined: number;
  failedEnrichment: number;
  needsReview: number;
  staleRunning: number;
  total: number;
}

export async function fetchStuckCounts(): Promise<StuckCounts> {
  return requestJson<StuckCounts>('/api/enrichment/stuck');
}

export interface FailedEnrichmentItem {
  id: number;
  title: string;
  artist?: string | null;
  album?: string | null;
  fileName: string;
  hasCoverArt: boolean;
  enrichmentError?: string | null;
  lastAttemptedAtUtc?: string | null;
}

export interface QuarantinedBuildItem {
  id: number;
  title: string;
  artist?: string | null;
  album?: string | null;
  fileName: string;
  hasCoverArt: boolean;
  libraryBuildError?: string | null;
  libraryBuildAttempts: number;
  lastAttemptedAtUtc?: string | null;
}

export interface StuckItemsResponse {
  failedEnrichment: FailedEnrichmentItem[];
  quarantined: QuarantinedBuildItem[];
}

export async function fetchStuckItems(): Promise<StuckItemsResponse> {
  return requestJson<StuckItemsResponse>('/api/enrichment/stuck/items');
}

export interface RebuildQuarantinedResponse {
  reset: number;
  jobId?: string | null;
}

export async function rebuildQuarantined(songIds?: number[]): Promise<RebuildQuarantinedResponse> {
  return requestJson<RebuildQuarantinedResponse>('/api/enrichment/rebuild/quarantined', {
    method: 'POST',
    ...(songIds && songIds.length > 0 ? { body: JSON.stringify({ songIds }) } : {})
  });
}

export interface EnrichSongResponse {
  songId: number;
  reset: boolean;
  outcome: string;
}

/** Enrich a single song now and return the outcome. Pass reset to clear prior attempts first. */
export async function enrichSong(songId: number, reset = false): Promise<EnrichSongResponse> {
  return requestJson<EnrichSongResponse>(`/api/enrichment/enrich/song/${songId}?reset=${reset}`, {
    method: 'POST'
  });
}

export interface EnrichFolderResponse {
  folder: string;
  enqueued: number;
  reset: boolean;
}

/** Enqueue every song under a source folder (recursively) for enrichment. */
export async function enrichFolder(path: string, reset = false): Promise<EnrichFolderResponse> {
  return requestJson<EnrichFolderResponse>(
    `/api/enrichment/enrich/folder?path=${encodeURIComponent(path)}&reset=${reset}`,
    { method: 'POST' }
  );
}

export interface TrackLyricsResponse {
  id: number;
  /** Absent for a guest: a shared song's answer carries the words they are shown, not its status. */
  lyricsStatus?: string;
  isInstrumental?: boolean | null;
  synced?: string | null;
  plain?: string | null;
  /** Which service the stored lyrics came from: "Lrclib" | "Genius" | "AppleMusic". */
  lyricsOrigin?: string | null;
  /** Genius's id for the lyrics' page, when `lyricsOrigin` is "Genius". */
  geniusSongId?: number | null;
  transcribedSynced?: string | null;
  transcribedPlain?: string | null;
  /**
   * The official synced lines with only the lines the AI heard timed, the rest left untagged (see
   * `parseLrcWithUntimed`). Present when the AI re-sync found the LRC's timestamps off; the AI view
   * shows it in place of `transcribedSynced`.
   */
  lineTimedSynced?: string | null;
  transcriptionStatus?: string | null;
  transcribedAtUtc?: string | null;
  transcriptionModel?: string | null;
  preferredLyricsSource?: string | null;
  /** How much of the lyrics being displayed came from an AI — drives the badge in every player. */
  lyricsProvenance?: LyricsProvenance | null;
  /** True when the stored transcription carries the official words re-timed, not the AI's own guess. */
  transcriptionAlignedToReference?: boolean | null;
  /** What the timing check concluded about the stored LRC's timestamps. */
  lyricsSyncStatus?: LyricsSyncStatus | null;
  /** Human-readable reason for a Suspect verdict, e.g. "the lyrics run 48s past the end of the track". */
  lyricsSyncIssue?: string | null;
  /** The constant shift the AI probe measured and applied, in ms. Non-null means the timing is AI-derived. */
  lyricsSyncOffsetMs?: number | null;
  lyricsSyncConfidence?: number | null;
  lyricsSyncCheckedAtUtc?: string | null;
  romanizedSynced?: string | null;
  romanizedPlain?: string | null;
  translatedSynced?: string | null;
  translatedPlain?: string | null;
  detectedLanguage?: string | null;
  lyricsTranslationStatus?: string | null;
  lyricsTranslatedAtUtc?: string | null;
  lyricsTranslationModel?: string | null;
  /** True when the stored translation was generated from lyrics that have since changed. */
  lyricsTranslationStale?: boolean | null;
}

// Opening the track panel mounts several LyricsPanel variants (card, fullscreen,
// desktop, mobile) that each ask for the same track, so the identical in-flight
// GETs are collapsed into one. Only in-flight requests share a promise — the
// entry is dropped once it settles, so a re-check or a later open still refetches.
const inFlightTrackLyrics = new Map<number, Promise<TrackLyricsResponse>>();

// The last answer per track, so Now Playing reopening on a song shows its lyrics at once instead of
// "Loading lyrics…" in the middle of its slide; the panel still fetches, and that fetch replaces it.
const lastTrackLyrics = new Map<number, TrackLyricsResponse>();
const LAST_TRACK_LYRICS_KEPT = 30;
// Successful lyrics writes per track. A read that was already on its way when one landed carries
// the state from before it, so it answers its caller but is never remembered.
const trackLyricsWrites = new Map<number, number>();
// Bumped at sign-out, so a read the previous account started is never remembered for the next.
let trackLyricsSession = 0;

/** Forgets every lyrics answer, at sign-out: they belong to the account that read them. */
export function resetTrackLyrics(): void {
  trackLyricsSession += 1;
  lastTrackLyrics.clear();
  inFlightTrackLyrics.clear();
  trackLyricsWrites.clear();
}

function lyricsWritten(trackId: number): void {
  trackLyricsWrites.set(trackId, (trackLyricsWrites.get(trackId) ?? 0) + 1);
  lastTrackLyrics.delete(trackId);
  inFlightTrackLyrics.delete(trackId);
}

/** Runs a lyrics write and, once it has succeeded, tells the lyrics reads above. */
async function writingLyrics<T>(trackId: number, write: Promise<T>): Promise<T> {
  // A write the previous account made says nothing about what the next one has read.
  const session = trackLyricsSession;
  const result = await write;
  if (session === trackLyricsSession) lyricsWritten(trackId);
  return result;
}

export function lastFetchedTrackLyrics(trackId: number): TrackLyricsResponse | undefined {
  return lastTrackLyrics.get(trackId);
}

export async function fetchTrackLyrics(trackId: number): Promise<TrackLyricsResponse> {
  if (offlineStore.active) {
    const media = await offlineStore.media(trackId);
    if (!media?.lyrics) return { id: trackId };
    const lyrics: TrackLyricsResponse = JSON.parse(media.lyrics);
    return lyrics.id === trackId ? lyrics : { id: trackId };
  }
  const pending = inFlightTrackLyrics.get(trackId);
  if (pending) return pending;
  const writesBefore = trackLyricsWrites.get(trackId) ?? 0;
  const session = trackLyricsSession;
  const request: Promise<TrackLyricsResponse> = requestJson<TrackLyricsResponse>(
    `/api/tracks/${trackId}/lyrics`
  )
    .then((lyrics) => {
      if (session !== trackLyricsSession) return lyrics;
      if ((trackLyricsWrites.get(trackId) ?? 0) !== writesBefore) return lyrics;
      lastTrackLyrics.delete(trackId);
      lastTrackLyrics.set(trackId, lyrics);
      if (lastTrackLyrics.size > LAST_TRACK_LYRICS_KEPT) {
        lastTrackLyrics.delete(lastTrackLyrics.keys().next().value!);
      }
      return lyrics;
    })
    .catch((err: unknown) => {
      // Gone, or no longer ours to read (a revoked grant): what was remembered must not be shown.
      // A read older than a write says nothing about what the write left behind.
      const current =
        session === trackLyricsSession && (trackLyricsWrites.get(trackId) ?? 0) === writesBefore;
      if (current && isRefusal(err)) lastTrackLyrics.delete(trackId);
      throw err;
    })
    .finally(() => {
      if (inFlightTrackLyrics.get(trackId) === request) inFlightTrackLyrics.delete(trackId);
    });
  inFlightTrackLyrics.set(trackId, request);
  return request;
}

export interface RecheckLyricsResponse {
  id: number;
  /** True when a lyrics source returned something better than what was stored (first lyrics, or an LRC). */
  updated: boolean;
  lyricsStatus: string;
  hasSyncedLyrics: boolean;
  hasPlainLyrics: boolean;
  lyricsLastAttemptedAtUtc?: string | null;
  lyricsNextRecheckAfterUtc?: string | null;
}

/**
 * Search the lyrics sources again for a track whose lyrics are missing or unsynced: the server walks the
 * enabled providers in their configured priority order (LRCLIB, Apple Music, Genius by default),
 * skips plain-only ones when plain lyrics are already stored, and stops at the first synced result.
 * The sources gain lyrics over time, and the background sweep only re-checks on a multi-day backoff —
 * this is the "I can see it at the source right now" escape hatch. It can only ever add lyrics, never
 * remove them, and re-tags the built file when it finds something.
 */
export async function recheckSongLyrics(songId: number): Promise<RecheckLyricsResponse> {
  return writingLyrics(
    songId,
    requestJson<RecheckLyricsResponse>(`/songs/${songId}/lyrics/recheck`, { method: 'POST' })
  );
}

export interface VerifyLyricsTimingResponse {
  id: number;
  lyricsSyncStatus: LyricsSyncStatus;
  lyricsSyncIssue?: string | null;
  lyricsSyncOffsetMs?: number | null;
  lyricsSyncConfidence?: number | null;
  lyricsSyncCheckedAtUtc?: string | null;
  lyricsProvenance?: LyricsProvenance | null;
  /** True when the check rewrote every timestamp — the caller must reload the lyrics text. */
  repaired: boolean;
  /** False when the verdict came from the free arithmetic checks alone and cost no API quota. */
  usedAi: boolean;
  /** True when the AI listen was wanted but could not run — provider rate limit, or budget spent. */
  deferred?: boolean | null;
}

/**
 * Check whether a track's stored LRC timestamps actually match its audio, and repair them when the
 * drift turns out to be one constant offset.
 *
 * Cheap by construction: the free arithmetic checks run first, and only if they cannot settle it does
 * the server transcribe a single ~30-second window of the track. It never rewrites the words — a
 * repair moves timestamps only, which is why a repaired track is labelled "AI Enhanced" rather than
 * "AI Generated".
 */
export async function verifyLyricsTiming(songId: number): Promise<VerifyLyricsTimingResponse> {
  return writingLyrics(
    songId,
    requestJson<VerifyLyricsTimingResponse>(`/songs/${songId}/lyrics/verify-timing`, {
      method: 'POST'
    })
  );
}

/** Choose which lyrics the synced viewer shows when both an LRCLIB version and an AI transcription exist. */
export async function setPreferredLyricsSource(
  songId: number,
  source: 'lrclib' | 'transcribed'
): Promise<{ id: number; preferredLyricsSource: string; lyricsTranslationStale?: boolean | null }> {
  return writingLyrics(
    songId,
    requestJson(`/songs/${songId}/lyrics/preferred?source=${source}`, { method: 'POST' })
  );
}

export interface TranscribeLyricsResponse {
  id: number;
  synced?: string | null;
  /** The official lines with only the heard ones timed; null unless the line timer retimed the song. */
  lineTimedSynced?: string | null;
  plain?: string | null;
  transcriptionStatus?: string | null;
  transcribedAtUtc?: string | null;
  model?: string | null;
  hasExistingLyrics?: boolean | null;
  /** True when this run re-timed the song's official lyrics rather than inventing its own words. */
  resynced?: boolean | null;
  /** The server's (possibly just-updated) display default — "Lrclib" or "Transcribed". */
  preferredLyricsSource?: string | null;
  /** True when the re-sync was auto-promoted to the display/file default. */
  promoted?: boolean | null;
  /** True when the built destination file was queued for a re-tag with the new lyrics. */
  retagQueued?: boolean | null;
  /** True when the fresh transcription made an existing pronunciation/translation stale. */
  lyricsTranslationStale?: boolean | null;
}

/**
 * Experimental: transcribe a song's audio via OpenAI Whisper into a synced LRC. The result is stored
 * separately from the LRCLIB lyrics (for side-by-side comparison). When the run re-timed the song's
 * existing official lyrics it is promoted to the display default and the built file is re-tagged;
 * a transcription with no reference lyrics is never promoted automatically.
 */
export async function transcribeSongLyrics(songId: number): Promise<TranscribeLyricsResponse> {
  return writingLyrics(
    songId,
    requestJson<TranscribeLyricsResponse>(`/songs/${songId}/lyrics/transcribe`, {
      method: 'POST'
    })
  );
}

export interface TranslateLyricsResponse {
  id: number;
  romanizedSynced?: string | null;
  romanizedPlain?: string | null;
  translatedSynced?: string | null;
  translatedPlain?: string | null;
  detectedLanguage?: string | null;
  lyricsTranslationStatus?: string | null;
  lyricsTranslatedAtUtc?: string | null;
  model?: string | null;
}

/**
 * Generate a pronunciation guide (romanization — Arabizi, pinyin, phonetic respelling…) and an English
 * translation of the song's lyrics via LLM. Display-only: stored apart from the real lyrics and never
 * written into file tags. An already-English song returns detectedLanguage "en" with all-null lyrics.
 */
export async function translateSongLyrics(songId: number): Promise<TranslateLyricsResponse> {
  return writingLyrics(
    songId,
    requestJson<TranslateLyricsResponse>(`/songs/${songId}/lyrics/translate`, {
      method: 'POST'
    })
  );
}

// ── Music videos (muted clip behind the full-screen player, slaved to the audio clock) ─────

export interface SongVideoInfo {
  status: 'Fetching' | 'Ready' | 'Failed';
  /** videoTime = audioTime + syncOffsetMs / 1000 (positive = the video has an intro). */
  syncOffsetMs: number;
  syncSource: 'SameSource' | 'AutoAligned' | 'Manual' | 'Unaligned';
  syncConfidence?: number | null;
  durationSeconds?: number | null;
  youTubeVideoId?: string | null;
  fetchedAtUtc: string;
  lastError?: string | null;
  /** Ready row whose mp4 vanished from disk — the stream would 404; offer a refetch instead. */
  fileMissing?: boolean;
  /**
   * The black bars baked into the frame, as the share of it each bar of a pair covers (top/bottom,
   * sides); null until the server has measured the file. The backdrop crops them (`cropMatte`).
   */
  letterbox?: number | null;
  pillarbox?: number | null;
}

/**
 * Sync + status info for the song's music video; null when none is attached. Non-404 failures
 * (network blips, 5xx while the API warms up) are retried briefly: the panel's Video tab and the
 * full-screen backdrop both gate on this response, so one dropped fetch at app start would
 * otherwise hide the video until the song changes.
 */
/** Owner reads `/songs/{id}/video`; a Friend session reads the grant-scoped twin. */
function songVideoInfoPath(songId: number): string {
  return `/songs/${songId}/video`;
}

export async function getSongVideoInfo(songId: number): Promise<SongVideoInfo | null> {
  for (let attempt = 0; ; attempt++) {
    try {
      return await requestJson<SongVideoInfo>(songVideoInfoPath(songId));
    } catch (err) {
      if (err instanceof ApiError && err.status === 404) return null;
      if (attempt >= 2) throw err;
      await new Promise((resolve) => setTimeout(resolve, 1000 * (attempt + 1)));
    }
  }
}

/**
 * Like {@link getSongVideoInfo}, but only a definitive answer settles it: a 2xx (info) or a 404
 * (no video attached). Every other failure — a network blip, a proxy 504 during a cold app start,
 * an API restart — is retried with capped backoff until `signal` aborts. The mount-time loads
 * behind the video backdrop and the panel's Video tab use this so one dropped fetch after a page
 * refresh can't masquerade as "no video, fetch it again"; `onRetry` lets them surface an
 * "unavailable, retrying" state meanwhile. Rejects only after an abort.
 */
export async function getSongVideoInfoUntilSettled(
  songId: number,
  opts: { signal: AbortSignal; onRetry?: () => void }
): Promise<SongVideoInfo | null> {
  const RETRY_DELAYS_MS = [1000, 2000, 5000, 10000, 15000];
  for (let attempt = 0; ; attempt++) {
    try {
      return await requestJson<SongVideoInfo>(songVideoInfoPath(songId));
    } catch (err) {
      if (err instanceof ApiError && err.status === 404) return null;
      if (opts.signal.aborted) throw err;
      opts.onRetry?.();
      const delay = RETRY_DELAYS_MS[Math.min(attempt, RETRY_DELAYS_MS.length - 1)];
      await new Promise((resolve) => setTimeout(resolve, delay));
      if (opts.signal.aborted) throw err;
    }
  }
}

/**
 * Queue a background YouTube fetch of the song's music video (~30–60s; poll
 * {@link getSongVideoInfo} until status leaves "Fetching"). Pass a YouTube URL to pin the exact
 * video; omitted, the backend searches by artist/title.
 */
export async function fetchSongVideo(songId: number, url?: string): Promise<SongVideoInfo> {
  return requestJson<SongVideoInfo>(`/songs/${songId}/video/fetch`, {
    method: 'POST',
    body: JSON.stringify({ url: url ?? null })
  });
}

/**
 * How much a candidate's picture actually moves over its whole runtime, measured from YouTube's
 * storyboard thumbnails before anything is downloaded. `Static` is the album-cover-for-three-minutes
 * case; `Unknown` means the probe could not measure it, never that it is bad.
 */
export type VideoMotion = 'Unknown' | 'Static' | 'LowMotion' | 'RealVideo';

export interface SongVideoCandidate {
  videoId: string;
  title: string;
  channel: string;
  durationSeconds: number | null;
  score: number;
  motion: VideoMotion;
  /** Bytes the download would write, or null when yt-dlp reported no size. */
  estimatedBytes: number | null;
  /** The upload's own frame is square — a cover image filling the screen. */
  squareSource: boolean;
  hasThumbnail: boolean;
  /** Already attached to this song. */
  isCurrent: boolean;
}

export interface SongVideoCandidates {
  /** How many leading candidates the client should measure via {@link probeSongVideoCandidate}. */
  probeLimit: number;
  candidates: SongVideoCandidate[];
  /** When this list was searched (ISO). */
  searchedAtUtc: string;
  /** Served from the list the server remembers for the song, not searched just now. */
  remembered: boolean;
}

/**
 * The song's music-video candidates, without downloading anything. The server remembers each
 * song's list (searched ahead of time for new songs, and by every earlier open) and serves it with
 * whatever was already measured; `refresh` searches YouTube again. A candidate still `"Unknown"` is
 * measured by a separate request ({@link probeSongVideoCandidate}), because probing several inline
 * made this call exceed the gateway timeout in production.
 */
export async function getSongVideoCandidates(
  songId: number,
  options: { refresh?: boolean } = {}
): Promise<SongVideoCandidates> {
  const query = options.refresh ? '?refresh=true' : '';
  return requestJson<SongVideoCandidates>(`/songs/${songId}/video/candidates${query}`);
}

export interface StoredVideoAuditRow {
  songId: number;
  artist: string | null;
  title: string | null;
  motion: VideoMotion;
  /** Mean luma change between sampled frames; null when the file could not be measured. */
  medianFrameDelta: number | null;
  fileBytes: number;
  durationSeconds: number | null;
  youTubeVideoId: string | null;
}

export interface StoredVideoAudit {
  measured: number;
  staticCount: number;
  staticBytes: number;
  totalBytes: number;
  /** More videos exist beyond the requested limit. */
  more: boolean;
  rows: StoredVideoAuditRow[];
}

/**
 * Measure the music videos already on disk and report which are static album covers, with the disk
 * they occupy. Read-only — removing one still goes through {@link deleteSongVideo}.
 */
export async function auditStoredVideos(limit = 50): Promise<StoredVideoAudit> {
  return requestJson<StoredVideoAudit>(`/musicvideos/audit?limit=${Math.round(limit)}`);
}

/**
 * Measure one candidate on demand: the leading few the list arrived without a verdict for, or a hit
 * further down the owner is considering. The server remembers the verdict with the song's list.
 */
export async function probeSongVideoCandidate(
  songId: number,
  videoId: string
): Promise<SongVideoCandidate> {
  return requestJson<SongVideoCandidate>(
    `/songs/${songId}/video/probe/${encodeURIComponent(videoId)}`
  );
}

/** Proxy URL for a candidate's YouTube still, so the browser never talks to YouTube directly. */
export function getSongVideoCandidateThumbnailUrl(songId: number, videoId: string): string {
  return `${API_PREFIX}/songs/${songId}/video/thumbnail/${encodeURIComponent(videoId)}`;
}

/** Manually nudge the audio↔video sync offset (marks it Manual). */
export async function setSongVideoOffset(songId: number, offsetMs: number): Promise<SongVideoInfo> {
  return requestJson<SongVideoInfo>(`/songs/${songId}/video/offset`, {
    method: 'PATCH',
    body: JSON.stringify({ offsetMs })
  });
}

/** Discard a manual/auto offset and re-run automatic alignment in the background. */
export async function resetSongVideoOffset(songId: number): Promise<SongVideoInfo> {
  return requestJson<SongVideoInfo>(`/songs/${songId}/video/offset`, {
    method: 'PATCH',
    body: JSON.stringify({ resetToAuto: true })
  });
}

/** Remove the song's music video (deletes the downloaded file). */
export async function deleteSongVideo(songId: number): Promise<void> {
  await fetch(`${API_PREFIX}/songs/${songId}/video`, { method: 'DELETE', cache: 'no-store' });
}

/**
 * Artist portrait endpoint: redirects to a verified Spotify/Deezer portrait (cached server-side by
 * normalized name) or 404s — callers fall back to an album cover / initials tile on error.
 */
export function getArtistImageUrl(name: string): string {
  return `${API_PREFIX}/api/artists/image?name=${encodeURIComponent(name)}&v=2`;
}

/** One artist's cached portrait, as the bulk map returns it: grid-sized `url` plus the hero `large`. */
export interface ArtistPortrait {
  url: string;
  large: string;
}

/** Max names per bulk request (the server's cap is 150). */
const ARTIST_IMAGES_CHUNK = 120;

/**
 * Max encoded length of one request's `names` value. Kestrel refuses a request line over 8 KB, and
 * a non-Latin or long classical name percent-encodes to several times its length, so a count
 * alone is not enough.
 */
const ARTIST_IMAGES_QUERY_BUDGET = 6000;

/** Splits names into requests that each stay under both the name cap and the encoded-length budget. */
export function chunkArtistNames(names: readonly string[]): string[][] {
  const chunks: string[][] = [];
  let current: string[] = [];
  let length = 0;
  for (const name of new Set(names)) {
    const encoded = encodeURIComponent(name).length + 3; // + the %0A separator
    // A single name over the budget cannot be asked for in bulk; its tile keeps the per-name URL.
    if (encoded > ARTIST_IMAGES_QUERY_BUDGET) continue;
    if (current.length >= ARTIST_IMAGES_CHUNK || length + encoded > ARTIST_IMAGES_QUERY_BUDGET) {
      chunks.push(current);
      current = [];
      length = 0;
    }
    current.push(name);
    length += encoded;
  }
  if (current.length > 0) chunks.push(current);
  return chunks;
}

/**
 * Fetch cached portraits for many artists in a handful of requests instead of one redirect per
 * tile. Names go newline-separated (commas occur inside artist names); each name is
 * encodeURIComponent'd. Artists without a cached row are simply absent — the API enqueues them
 * for background prefetch, and the caller keeps its per-name fallback for those.
 */
export async function fetchArtistImages(
  names: readonly string[]
): Promise<Map<string, ArtistPortrait>> {
  const map = new Map<string, ArtistPortrait>();
  await Promise.all(
    chunkArtistNames(names).map(async (chunk) => {
      const query = chunk.map((n) => encodeURIComponent(n)).join('%0A');
      try {
        const res = await fetch(`${API_PREFIX}/api/artists/images?names=${query}`);
        if (!res.ok) return;
        const body = (await res.json()) as {
          images?: Record<string, { url: string | null; large: string | null } | null>;
        };
        for (const name of chunk) {
          const entry = body.images?.[name];
          if (entry?.url) map.set(name, { url: entry.url, large: entry.large ?? entry.url });
        }
      } catch {
        // Best-effort: missing portraits fall back to the per-name endpoint / album cover.
      }
    })
  );
  return map;
}

// ── Share links (owner-only management; the public consumption lives in share-client.ts) ─────

export interface SongShareView {
  id: number;
  token: string;
  scope: 'Song' | 'Album';
  songId: number;
  skin?: string | null;
  createdAtUtc: string;
  title: string;
  artist?: string | null;
  album?: string | null;
}

/**
 * Create a public share link for a song (or its whole album). Idempotent per (song, scope):
 * re-sharing hands back the existing active link instead of minting a new token.
 */
export async function createSongShare(
  songId: number,
  scope: 'song' | 'album',
  skin?: string | null
): Promise<SongShareView> {
  return requestJson<SongShareView>('/api/shares', {
    method: 'POST',
    body: JSON.stringify(skin === undefined ? { songId, scope } : { songId, scope, skin })
  });
}

export async function listSongShares(): Promise<SongShareView[]> {
  return requestJson<SongShareView[]>('/api/shares');
}

export async function revokeSongShare(id: number): Promise<void> {
  return requestVoid(
    `/api/shares/${id}`,
    { method: 'DELETE' },
    'Could not revoke this share link. Try again in a moment.'
  );
}

/** A share link — active or revoked — with how often it was opened and played, all time. */
export interface ShareStatsRow {
  id: number;
  token: string;
  scope: 'Song' | 'Album';
  songId: number;
  createdAtUtc: string;
  revokedAtUtc?: string | null;
  title: string;
  artist?: string | null;
  album?: string | null;
  /** Opens of the share page (repeats by one visitor within 30 minutes count once). */
  views: number;
  /** Distinct visitors, each counted once per day. */
  visitors: number;
  plays: number;
  lastViewedAtUtc?: string | null;
}

export interface ShareDailyPoint {
  /** The caller's local calendar day, `YYYY-MM-DD`. */
  date: string;
  views: number;
  visitors: number;
  plays: number;
}

export interface ShareStatsDetail {
  share: ShareStatsRow;
  /** One point per day from the link's first day (or `days` ago) through today, zeros included. */
  daily: ShareDailyPoint[];
  /** Opens by where they came from, most first. A null source is "direct or unknown". */
  sources: { source?: string | null; views: number }[];
  /** Plays per track, most first. Only tracks that were played. */
  tracks: { songId: number; title: string; plays: number }[];
}

/** Every share link you made, newest first, with its counts. */
export async function fetchShareStatsList(): Promise<ShareStatsRow[]> {
  return requestJson<ShareStatsRow[]>('/api/shares/stats');
}

/** One link's counts, per-day series (in this browser's time zone), sources and track plays. */
export async function fetchShareStats(id: number, days = 30): Promise<ShareStatsDetail> {
  const params = new URLSearchParams({
    days: String(days),
    tzOffsetMinutes: String(new Date().getTimezoneOffset())
  });
  return requestJson<ShareStatsDetail>(`/api/shares/${id}/stats?${params}`);
}

/** The public URL a friend opens — same origin, so it works for every deployment. */
export function shareUrl(token: string): string {
  return `${location.origin}/share/${encodeURIComponent(token)}`;
}

// ── Chat (between the accounts of this instance) ─────────────────────────────

export async function fetchChatPeople(): Promise<ChatPerson[]> {
  return requestJson<ChatPerson[]>('/api/chat/people');
}

export async function fetchChatConversation(id: string): Promise<ChatConversation> {
  return requestJson<ChatConversation>(`/api/chat/conversations/${encodeURIComponent(id)}`);
}

export async function startChatConversation(userId: string): Promise<ChatConversation> {
  return requestJson<ChatConversation>('/api/chat/conversations', {
    method: 'POST',
    body: JSON.stringify({ userId })
  });
}

export async function fetchChatMessages(
  conversationId: string,
  opts: { before?: number; after?: number; limit?: number } = {}
): Promise<ChatMessagePage> {
  const q = new URLSearchParams();
  if (opts.before != null) q.set('before', String(opts.before));
  if (opts.after != null) q.set('after', String(opts.after));
  if (opts.limit != null) q.set('limit', String(opts.limit));
  const query = q.toString();
  return requestJson<ChatMessagePage>(
    `/api/chat/conversations/${encodeURIComponent(conversationId)}/messages${query ? `?${query}` : ''}`
  );
}

export async function sendChatMessage(
  conversationId: string,
  draft: ChatDraft
): Promise<ChatMessage> {
  return requestJson<ChatMessage>(
    `/api/chat/conversations/${encodeURIComponent(conversationId)}/messages`,
    {
      method: 'POST',
      body: JSON.stringify(draft)
    }
  );
}

/** The same message to several people, each in their own direct chat (Send to…, the share sheet). */
export async function sendChatToPeople(
  recipientIds: string[],
  draft: ChatDraft
): Promise<{ messages: ChatMessage[] }> {
  return requestJson<{ messages: ChatMessage[] }>('/api/chat/send', {
    method: 'POST',
    body: JSON.stringify({ recipientIds, ...draft })
  });
}

// ── Push notifications ───────────────────────────────────────────────────────

export async function sendTestPush(): Promise<{ subscriptions: number; delivered: number }> {
  return requestJson<{ subscriptions: number; delivered: number }>('/api/push/test', {
    method: 'POST'
  });
}

// ── Friends (owner-only management: invites + grants) ────────────────────────

export interface FriendInviteView {
  id: string;
  email: string;
  /** Present on creation only — the DB stores a hash, so the URL can't be re-shown later. */
  inviteUrl?: string;
  createdAtUtc?: string;
  expiresAtUtc: string;
  emailSent?: boolean;
  emailInLogs?: boolean;
  emailSendFailed?: boolean;
}

export interface FriendGrantView {
  id: number;
  scope: 'Album' | 'Artist' | 'Library';
  artist?: string | null;
  album?: string | null;
  createdAtUtc: string;
}

/**
 * What an admin may grant a person. Names match the server's `Capability` flags and travel as
 * strings, never a bitmask, so the frontend never does bit math.
 */
export type Capability = 'DownloadMusic' | 'TrackListening' | 'ManageOwnShares' | 'Administer';

export interface FriendView {
  id: string;
  email: string;
  displayName?: string | null;
  isDisabled: boolean;
  createdAtUtc: string;
  lastLoginAtUtc?: string | null;
  /** When they asked for their account to be deleted. It is done by hand, within 30 days. */
  deletionRequestedAtUtc?: string | null;
  /** "Admin" | "Demo" | "Member", for display. Prefer `isAdmin`. */
  role?: string;
  isAdmin?: boolean;
  /** EFFECTIVE capabilities — an admin lists every one regardless of what is stored. */
  capabilities?: Capability[];
  grants: FriendGrantView[];
}

/**
 * Create (or rotate) the invite link for an email. Re-inviting the same address replaces the
 * token — the previous link stops working — which is also how "resend" works.
 */
export async function createFriendInvite(
  email: string,
  sendEmail?: boolean
): Promise<FriendInviteView> {
  return requestJson<FriendInviteView>('/api/people/invites', {
    method: 'POST',
    body: JSON.stringify({ email, sendEmail })
  });
}

export async function listFriendInvites(): Promise<FriendInviteView[]> {
  return requestJson<FriendInviteView[]>('/api/people/invites');
}

export async function revokeFriendInvite(id: string): Promise<void> {
  return requestVoid(
    `/api/people/invites/${id}`,
    { method: 'DELETE' },
    'Could not revoke this invite. Try again in a moment.'
  );
}

export async function listFriends(): Promise<FriendView[]> {
  return requestJson<FriendView[]>('/api/people');
}

/** Remove a friend: disables their account, kills their sessions, revokes their grants. */
export async function removeFriend(userId: string): Promise<void> {
  return requestVoid(
    `/api/people/${userId}`,
    { method: 'DELETE' },
    'Could not remove this person. Try again in a moment.'
  );
}

export async function createFriendGrant(
  userId: string,
  grant: { scope: 'album' | 'artist' | 'library'; artist?: string; album?: string }
): Promise<FriendGrantView> {
  return requestJson<FriendGrantView>(`/api/people/${userId}/grants`, {
    method: 'POST',
    body: JSON.stringify(grant)
  });
}

/**
 * Replace a person's capabilities with the given set.
 *
 * The whole desired set is sent, not a delta, so the call is idempotent and two admins toggling
 * different switches cannot interleave into a state neither asked for. Including "Administer"
 * promotes the account; omitting it demotes. The server refuses to change your own capabilities
 * or to demote the last remaining admin.
 */
export async function updatePersonCapabilities(
  userId: string,
  capabilities: Capability[]
): Promise<FriendView> {
  return requestJson<FriendView>(`/api/people/${userId}/capabilities`, {
    method: 'PATCH',
    body: JSON.stringify({ capabilities })
  });
}

export async function revokeFriendGrant(userId: string, grantId: number): Promise<void> {
  return requestVoid(
    `/api/people/${userId}/grants/${grantId}`,
    { method: 'DELETE' },
    'Could not revoke access. Try again in a moment.'
  );
}

// ── Likes + play reporting ───────────────────────────────────────────────────

/**
 * Record a playback start (bumps play count + last-played). Fire-and-forget from the player;
 * demo sessions are write-blocked server-side, so callers should swallow failures.
 */
export async function reportSongPlayed(
  songId: number
): Promise<{ id: number; playCount: number; lastPlayedAtUtc: string }> {
  const path = `/songs/${songId}/played`;
  return requestJson<{ id: number; playCount: number; lastPlayedAtUtc: string }>(path, {
    method: 'POST'
  });
}

// ── Track review API ──────────────────────────────────────────────────────────

export interface ManualReviewRequest {
  decision: 'approve' | 'reject';
  rejectReason?: string;
  artist?: string;
  albumArtist?: string;
  album?: string;
  title?: string;
  year?: number;
  trackNumber?: number;
}

export interface ManualReviewResponse {
  id: number;
  fileName: string;
  decision: string;
  enrichmentStatus: number;
  libraryBuildStatus: number;
  artist?: string | null;
  album?: string | null;
  title?: string | null;
  year?: number | null;
}

export async function submitManualReview(
  songId: number,
  request: ManualReviewRequest
): Promise<ManualReviewResponse> {
  return requestJson<ManualReviewResponse>(`/songs/${songId}/manual-review`, {
    method: 'PATCH',
    body: JSON.stringify(request)
  });
}

export interface UpdateSongMetadataRequest {
  title?: string;
  artist?: string;
  albumArtist?: string;
  album?: string;
  year?: number;
  trackNumber?: number;
  discNumber?: number;
  genre?: string;
  clearYear?: boolean;
  clearTrackNumber?: boolean;
  clearDiscNumber?: boolean;
}

export interface UpdateSongMetadataResponse {
  id: number;
  fileName: string;
  title?: string | null;
  artist?: string | null;
  albumArtist?: string | null;
  album?: string | null;
  year?: number | null;
  trackNumber?: number | null;
  discNumber?: number | null;
  genre?: string | null;
  enrichmentStatus: number;
  libraryBuildStatus: number;
  isManuallyApproved: boolean;
  manuallyApprovedAtUtc?: string | null;
  hasCoverArt: boolean;
  coverVersion?: string | null;
}

export async function updateSongMetadata(
  songId: number,
  request: UpdateSongMetadataRequest
): Promise<UpdateSongMetadataResponse> {
  return requestJson<UpdateSongMetadataResponse>(`/songs/${songId}/metadata`, {
    method: 'PATCH',
    body: JSON.stringify(request)
  });
}

export interface UploadSongCoverResponse {
  id: number;
  hasCoverArt: boolean;
  coverUpdatedAtUtc?: string | null;
  coverVersion?: string | null;
  contentType: string;
}

export async function uploadSongCover(
  songId: number,
  file: File
): Promise<UploadSongCoverResponse> {
  const form = new FormData();
  form.append('file', file);
  const path = `/songs/${songId}/cover`;
  const response = await fetch(`${API_PREFIX}${path}`, {
    method: 'PUT',
    body: form,
    cache: 'no-store'
  });
  await throwIfFailed(path, response, 'Could not upload cover image');
  return (await response.json()) as UploadSongCoverResponse;
}

export interface BulkApproveResponse {
  minConfidence: number;
  approvedCount: number;
  approvedIds: number[];
  skippedCount: number;
  skippedIds: number[];
}

export async function bulkApprove(minConfidence = 0.75): Promise<BulkApproveResponse> {
  return requestJson<BulkApproveResponse>('/songs/bulk-approve', {
    method: 'POST',
    body: JSON.stringify({ minConfidence })
  });
}

// ── Reported downloads ────────────────────────────────────────────────────────

/** What was wrong with a download. The server's `SongReportReason` names. */
export type SongReportReason = 'WrongSong' | 'WrongVersion' | 'BadAudio' | 'Other';

/**
 * A report of a wrong download: a snapshot of what was asked for (`requested*`, the wishlist item),
 * what arrived (`title`, `artist`, …) and how (`downloadProvider`, `downloadedSourceId`), taken when
 * it was made — the removal resets the wishlist item, so these are the only copy.
 */
export interface SongReport {
  id: number;
  songId: number | null;
  reason: SongReportReason;
  note: string | null;
  title: string | null;
  artist: string | null;
  album: string | null;
  durationMs: number | null;
  fileName: string | null;
  matchedBy: string | null;
  matchConfidence: number | null;
  wishlistItemId: number | null;
  origin: WishlistItemOrigin | null;
  requestedTitle: string | null;
  requestedArtist: string | null;
  requestedAlbum: string | null;
  requestedDurationMs: number | null;
  spotifyTrackId: string | null;
  deezerTrackId: string | null;
  isrc: string | null;
  downloadProvider: string | null;
  /** The provider's id for what the audio came from — for yt-dlp, the YouTube video id. */
  downloadedSourceId: string | null;
  sourceUrl: string | null;
  /** When the report took the song out of the library; null when it only recorded it. */
  removedAtUtc: string | null;
  createdAtUtc: string;
}

/**
 * Report a downloaded track as wrong. With `remove` (the default) it also leaves the library: its
 * downloaded file and library copy are deleted and its wishlist item is parked as a failure. A file
 * from your own music folder cannot be removed this way (409) — MusicHoarder never deletes there.
 */
export async function reportSong(
  songId: number,
  body: { reason: SongReportReason; note?: string | null; remove?: boolean }
): Promise<SongReport> {
  return requestJson<SongReport>(`/api/songs/${songId}/report`, {
    method: 'POST',
    body: JSON.stringify(body)
  });
}

export async function listSongReports(): Promise<SongReport[]> {
  return requestJson<SongReport[]>('/api/song-reports');
}

// ── Spotify API ───────────────────────────────────────────────────────────────

export interface SpotifyStatusResponse {
  connected: boolean;
  connectedAt?: string | null;
  hasCredentials: boolean;
  tokenExpired: boolean;
  /** Connected with the permission to save to Liked Songs; false until a connection made before that scope existed is redone. */
  canSaveLikes: boolean;
  /** Spotify ended the login: not connected, and only a new authorization brings it back. */
  reconnectNeeded: boolean;
  /** When Spotify is expected to end a working login; null when that is unknown. */
  loginExpiresAt?: string | null;
  loginExpiresSoon: boolean;
}

export interface SpotifyConnectResponse {
  authorizationUrl: string;
  state: string;
}

export interface SpotifyCredentialsResponse {
  clientId?: string | null;
  hasClientSecret: boolean;
}

export type SpotifyLibraryMatchStatus = 'InLibrary' | 'PossibleMatch' | 'NotInLibrary';

export interface SpotifyLibraryMatchInfo {
  matchStatus: SpotifyLibraryMatchStatus;
  matchedSongId: number | null;
  matchConfidence: number | null;
  matchedTitle?: string | null;
  matchedArtist?: string | null;
  matchedEnrichmentStatus?: string | null;
}

export interface SpotifyApiTrack {
  spotifyId: string;
  title: string;
  artist: string;
  album: string;
  albumArt?: string | null;
  durationMs: number;
  addedAt: string;
  libraryMatch?: SpotifyLibraryMatchInfo | null;
  /** True when this Spotify track is already on the owner's wishlist (any status). */
  isInWishlist?: boolean;
}

export interface SpotifyLikedSongsApiResponse {
  total: number;
  offset: number;
  limit: number;
  items: SpotifyApiTrack[];
}

export interface SpotifyApiPlaylist {
  spotifyId: string;
  name: string;
  description?: string | null;
  imageUrl?: string | null;
  trackCount: number;
  ownerName?: string | null;
}

export interface SpotifyPlaylistsApiResponse {
  items: SpotifyApiPlaylist[];
}

export interface SpotifyPlaylistTracksApiResponse {
  total: number;
  offset: number;
  limit: number;
  items: SpotifyApiTrack[];
}

export async function fetchSpotifyStatus(): Promise<SpotifyStatusResponse> {
  return requestJson<SpotifyStatusResponse>('/api/spotify/status');
}

export async function fetchSpotifyConnectUrl(): Promise<SpotifyConnectResponse> {
  return requestJson<SpotifyConnectResponse>('/api/spotify/connect');
}

export async function disconnectSpotify(): Promise<{ message: string }> {
  return requestJson<{ message: string }>('/api/spotify/disconnect', { method: 'DELETE' });
}

export async function fetchSpotifyCredentials(): Promise<SpotifyCredentialsResponse> {
  return requestJson<SpotifyCredentialsResponse>('/api/spotify/credentials');
}

export async function saveSpotifyCredentials(
  clientId: string,
  clientSecret: string
): Promise<{ message: string }> {
  return requestJson<{ message: string }>('/api/spotify/credentials', {
    method: 'PUT',
    body: JSON.stringify({ clientId, clientSecret })
  });
}

export async function fetchSpotifyLikedSongs(
  offset = 0,
  limit = 50
): Promise<SpotifyLikedSongsApiResponse> {
  return requestJson<SpotifyLikedSongsApiResponse>(
    `/api/spotify/liked-songs?offset=${offset}&limit=${limit}`
  );
}

export async function fetchSpotifyPlaylists(): Promise<SpotifyPlaylistsApiResponse> {
  return requestJson<SpotifyPlaylistsApiResponse>('/api/spotify/playlists');
}

export async function fetchSpotifyPlaylistTracks(
  playlistId: string,
  offset = 0,
  limit = 50
): Promise<SpotifyPlaylistTracksApiResponse> {
  return requestJson<SpotifyPlaylistTracksApiResponse>(
    `/api/spotify/playlists/${playlistId}/tracks?offset=${offset}&limit=${limit}`
  );
}

// ── Wishlist API ──────────────────────────────────────────────────────────────

export type WishlistItemStatus =
  | 'Pending'
  | 'SkippedOwned'
  | 'Downloading'
  | 'Downloaded'
  | 'Failed'
  | 'NotFound';

export type WishlistSourceType =
  | 'LikedSongs'
  | 'Playlist'
  | 'SpotifyArchivePlaylist'
  | 'DeezerPlaylist'
  | 'YouTubePlaylist';

export interface WishlistItem {
  id: number;
  /** Null for Deezer-sourced items — use {@link deezerTrackId} instead. */
  spotifyTrackId: string | null;
  /** Set for tracks sourced from a Deezer playlist; null for Spotify-sourced items. */
  deezerTrackId?: string | null;
  title: string;
  artist: string;
  album?: string | null;
  isrc?: string | null;
  durationMs: number;
  albumArt?: string | null;
  spotifyAddedAtUtc?: string | null;
  status: WishlistItemStatus;
  downloadProvider?: string | null;
  downloadedFilePath?: string | null;
  downloadedSongId?: number | null;
  attemptCount: number;
  lastError?: string | null;
  /**
   * For a Failed item: when the downloader will try again on its own. Null means it has given up
   * (attempt cap reached, or an older failure) until you press Retry.
   */
  nextAttemptAtUtc?: string | null;
  /**
   * Set when a lower-priority provider delivered the file because this preferred one was unreachable
   * at the time (e.g. "spotiflac"). The quality-upgrade sweep offers the song to it again later.
   */
  fallbackFromProvider?: string | null;
  libraryEnrichmentStatus?: string | null;
  libraryBuildStatus?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
  /** Who queued it: you, or album completion filling in a record you already owned part of. */
  origin?: WishlistItemOrigin | null;
  /** Structured per-provider download attempts (admin-only; stripped for non-admin callers). */
  providerAttempts?: WishlistProviderAttempt[] | null;
}

export interface WishlistProviderAttempt {
  provider: string;
  status: string;
  error?: string | null;
}

export interface WishlistCandidate {
  videoId: string;
  title: string;
  channel: string;
  durationSeconds?: number | null;
  thumbnailUrl?: string | null;
  url: string;
  isCleanEdit?: boolean;
}

export interface WishlistCandidatesResponse {
  query: string;
  candidates: WishlistCandidate[];
  error?: string | null;
}

/** Which slice of the wishlist to page through. Defaults to what you asked for. */
export type WishlistSourceFilter = 'user' | 'albumfill' | 'all';

export type WishlistItemOrigin =
  | 'UserRequested'
  | 'AlbumCompletion'
  | 'ArtistRequest'
  | 'ArtistMonitor';

export interface WishlistItemsResponse {
  total: number;
  offset: number;
  limit: number;
  items: WishlistItem[];
  hasOutstanding?: boolean;
  failedCount?: number;
}

export interface WishlistSource {
  id: number;
  sourceType: WishlistSourceType;
  spotifyPlaylistId?: string | null;
  /** Set for Deezer-playlist sources; null for Spotify sources. */
  deezerPlaylistId?: string | null;
  /** Set for YouTube-playlist sources (the link's `list=` id). */
  youTubePlaylistId?: string | null;
  /** Which upstream this source syncs from. */
  provider: 'spotify' | 'deezer' | 'youtube';
  name: string;
  imageUrl?: string | null;
  autoSync: boolean;
  lastSyncedAtUtc?: string | null;
  createdAtUtc: string;
  itemCount: number;
}

export interface AddWishlistSourceResult {
  sourceId: number;
  /** The snapshot runs in the background; tracks appear on the wishlist progressively. */
  queued: boolean;
}

/**
 * One page of the wishlist. `source` defaults to `user` server-side: album-completion items are a
 * background drip that can outnumber real wishlist rows by orders of magnitude, and since this is
 * paged they would otherwise fill every page before a track you asked for appeared.
 */
export async function fetchWishlist(
  status?: WishlistItemStatus,
  offset = 0,
  limit = 50,
  source?: WishlistSourceFilter,
  signal?: AbortSignal
): Promise<WishlistItemsResponse> {
  const params = new URLSearchParams({ offset: String(offset), limit: String(limit) });
  if (status) params.set('status', status);
  if (source) params.set('source', source);
  return requestJson<WishlistItemsResponse>(`/api/wishlist?${params.toString()}`, { signal });
}

export interface AlbumCompletionRunResult {
  albumsExamined: number;
  tracksQueued: number;
  albumsFilled: number;
  albumsSkipped: number;
  albumsAlreadyComplete: number;
  /** Set when the pass stopped before examining anything; null when it genuinely ran. */
  idleReason: string | null;
}

/**
 * Run one album-completion pass now. The background loop only ticks hourly, so this is what makes
 * flipping the toggle do something you can see — and the result is what lets us explain a zero,
 * which is a perfectly normal outcome.
 */
export async function runAlbumCompletion(): Promise<AlbumCompletionRunResult> {
  return requestJson<AlbumCompletionRunResult>('/api/wishlist/complete-albums', { method: 'POST' });
}

/** Plain-English summary of a completion pass, for the Wishlist banner. */
export function albumCompletionSummary(r: AlbumCompletionRunResult): string {
  switch (r.idleReason) {
    case 'downloads-disabled':
      return 'Album completion needs wishlist downloads enabled first.';
    case 'disabled':
      return 'Album completion is off.';
    case 'at-pending-ceiling':
      return 'Already enough queued — completion pauses until the downloader catches up.';
    case 'library-empty':
      return 'No music in your library yet — nothing to complete.';
    case 'no-canonical-albums':
      return "No album has a reconciled tracklist yet. That's built in the background as tracks finish enriching; try again in a few minutes.";
    case 'no-candidates':
      return 'Nothing new to check — every eligible album has been looked at recently.';
    default:
      break;
  }

  if (r.tracksQueued > 0) {
    const albums = `${r.albumsFilled} album${r.albumsFilled === 1 ? '' : 's'}`;
    return `Queued ${r.tracksQueued} missing track${r.tracksQueued === 1 ? '' : 's'} across ${albums}.`;
  }

  // A zero here is a real answer, not a failure — say which kind.
  const parts: string[] = [];
  if (r.albumsAlreadyComplete > 0) parts.push(`${r.albumsAlreadyComplete} already complete`);
  if (r.albumsSkipped > 0) parts.push(`${r.albumsSkipped} skipped (compilations or singles)`);
  const detail = parts.length > 0 ? ` — ${parts.join(', ')}` : '';
  return `Checked ${r.albumsExamined} album${r.albumsExamined === 1 ? '' : 's'}, nothing to queue${detail}.`;
}

/** Queue one canonical album track you're missing (the album page's "Get this track"). */
export async function acquireCanonicalTrack(canonicalTrackId: number): Promise<{
  wishlistItemId: number;
  alreadyQueued?: boolean;
  requeued?: boolean;
  status?: string;
}> {
  return requestJson(`/api/albums/tracks/${canonicalTrackId}/acquire`, { method: 'POST' });
}

export async function fetchWishlistSources(): Promise<{ sources: WishlistSource[] }> {
  return requestJson<{ sources: WishlistSource[] }>('/api/wishlist/sources');
}

export async function addWishlistSource(
  type: WishlistSourceType,
  options: {
    playlistId?: string;
    deezerPlaylistId?: string;
    youTubePlaylistId?: string;
    autoSync?: boolean;
  } = {}
): Promise<AddWishlistSourceResult> {
  // Send both `type`/`sourceType` and `playlistId`/`deezerPlaylistId` so the request satisfies the
  // established Spotify shape and the new Deezer contract regardless of which field names the API
  // binds — a Deezer subscribe carries `deezerPlaylistId`, a Spotify one carries `playlistId`, a
  // YouTube one `youTubePlaylistId`.
  return requestJson<AddWishlistSourceResult>('/api/wishlist/sources', {
    method: 'POST',
    body: JSON.stringify({
      type,
      sourceType: type,
      playlistId: options.playlistId,
      deezerPlaylistId: options.deezerPlaylistId,
      youTubePlaylistId: options.youTubePlaylistId,
      autoSync: options.autoSync ?? false
    })
  });
}

/**
 * Subscribe to a playlist a link resolved to ({@link resolveDiscoverUrl}), with auto-sync on: new
 * tracks added to it later are wishlisted (and downloaded) on their own.
 */
export async function subscribeToResolvedPlaylist(
  r: DiscoverResolveResult
): Promise<AddWishlistSourceResult> {
  switch (r.provider) {
    case 'deezer':
      return addWishlistSource('DeezerPlaylist', {
        deezerPlaylistId: r.playlistId,
        autoSync: true
      });
    case 'youtube':
      return addWishlistSource('YouTubePlaylist', {
        youTubePlaylistId: r.playlistId,
        autoSync: true
      });
    case 'spotifyArchive':
      return addWishlistSource('SpotifyArchivePlaylist', {
        playlistId: r.playlistId,
        autoSync: true
      });
    default:
      return addWishlistSource('Playlist', { playlistId: r.playlistId, autoSync: true });
  }
}

/** The name a playlist provider goes by in the UI. */
export function playlistProviderLabel(provider: DiscoverResolveProvider): string {
  switch (provider) {
    case 'deezer':
      return 'Deezer';
    case 'youtube':
      return 'YouTube';
    case 'spotify':
    case 'spotifyArchive':
      return 'Spotify';
  }
}

export async function setWishlistSourceAutoSync(
  id: number,
  autoSync: boolean
): Promise<{ id: number; autoSync: boolean }> {
  return requestJson<{ id: number; autoSync: boolean }>(`/api/wishlist/sources/${id}`, {
    method: 'PATCH',
    body: JSON.stringify({ autoSync })
  });
}

export async function removeWishlistSource(id: number): Promise<{ message: string }> {
  return requestJson<{ message: string }>(`/api/wishlist/sources/${id}`, { method: 'DELETE' });
}

export async function fetchWishlistCandidates(
  id: number,
  query?: string,
  signal?: AbortSignal
): Promise<WishlistCandidatesResponse> {
  const params = new URLSearchParams();
  if (query && query.trim().length > 0) params.set('q', query.trim());
  const qs = params.toString();
  return requestJson<WishlistCandidatesResponse>(
    `/api/wishlist/items/${id}/candidates${qs ? `?${qs}` : ''}`,
    { signal }
  );
}

export async function retryWishlistItem(
  id: number,
  options?: { sourceUrl?: string; provider?: string }
): Promise<{
  id: number;
  status: WishlistItemStatus;
  sourceUrl?: string | null;
  provider?: string | null;
}> {
  const hasBody = options && (options.sourceUrl || options.provider);
  return requestJson<{
    id: number;
    status: WishlistItemStatus;
    sourceUrl?: string | null;
    provider?: string | null;
  }>(`/api/wishlist/items/${id}/retry`, {
    method: 'POST',
    ...(hasBody ? { body: JSON.stringify(options) } : {})
  });
}

export async function removeWishlistItem(id: number): Promise<{ message: string }> {
  return requestJson<{ message: string }>(`/api/wishlist/items/${id}`, { method: 'DELETE' });
}

/** `leftOut`: failed rows a member's request limit kept back (absent for an unlimited caller). */
export async function retryFailedWishlistItems(): Promise<{ reset: number; leftOut?: number }> {
  return requestJson<{ reset: number; leftOut?: number }>('/api/wishlist/items/retry-failed', {
    method: 'POST'
  });
}

export async function triggerWishlistDownload(): Promise<{ jobId: string }> {
  return requestJson<{ jobId: string }>('/api/wishlist/download', { method: 'POST' });
}

// ── Add from URL (single-track import) ─────────────────────────────────────────
// Paste a Spotify track or YouTube video URL → resolve to editable metadata → queue a download.
// The download flows through the normal pipeline and (on a Push instance) auto-syncs to the public
// receiver once built.

export type ImportSource = 'spotify' | 'youtube';

export interface ImportResolveResult {
  source: ImportSource;
  title: string;
  artist: string;
  album: string | null;
  durationMs: number;
  coverUrl: string | null;
  spotifyTrackId: string | null;
  isrc: string | null;
  sourceUrl: string | null;
}

export interface ImportTrackPayload {
  /** Omitted for a Deezer catalog track, which names itself with `deezerTrackId`. */
  source?: ImportSource;
  /** A Deezer track id from the catalog search; the server fills and validates the rest. */
  deezerTrackId?: string | null;
  title: string;
  artist: string;
  album?: string | null;
  durationMs?: number | null;
  coverUrl?: string | null;
  spotifyTrackId?: string | null;
  isrc?: string | null;
  sourceUrl?: string | null;
  /** "Also download the music video" — omit/null to follow the server default. */
  downloadMusicVideo?: boolean | null;
}

export interface ImportTrackResult {
  wishlistItemId: number;
  jobStarted: boolean;
  jobId: string | null;
  /** The item's wishlist status after the import (absent from servers older than this field). */
  status?: string;
}

/** Resolve a pasted Spotify/YouTube track URL into editable, download-ready metadata. */
export async function resolveImportUrl(url: string): Promise<ImportResolveResult> {
  return requestJson<ImportResolveResult>('/api/import/resolve', {
    method: 'POST',
    body: JSON.stringify({ url })
  });
}

/** Queue a resolved (possibly edited) track for download. */
export async function importTrack(payload: ImportTrackPayload): Promise<ImportTrackResult> {
  return requestJson<ImportTrackResult>('/api/import', {
    method: 'POST',
    body: JSON.stringify(payload)
  });
}

// ── Find music (Deezer catalog search, 30 s previews, full songs through YouTube) ─────────────

export interface CatalogTrack {
  deezerId: string;
  title: string;
  artist: string;
  album: string | null;
  durationMs: number;
  coverUrl: string | null;
  explicit: boolean;
  hasPreview: boolean;
  /** The wishlist item's status when the track is already queued, else null. */
  wishlistStatus: string | null;
  albumId?: string | null;
  artistId?: string | null;
  /** Set only on an album's tracklist. */
  disc?: number | null;
  position?: number | null;
}

export interface CatalogArtistHit {
  deezerId: string;
  name: string;
  pictureUrl: string | null;
  fans: number;
  albumCount: number;
}

export interface CatalogAlbumHit {
  deezerId: string;
  title: string;
  artist: string;
  artistId: string | null;
  coverUrl: string | null;
  kind: ArtistReleaseKind;
  trackCount: number;
  explicit: boolean;
}

export interface CatalogSearchResult {
  artists: CatalogArtistHit[];
  albums: CatalogAlbumHit[];
  tracks: CatalogTrack[];
}

export interface CatalogAlbum {
  deezerId: string;
  title: string;
  artist: string;
  artistId: string | null;
  /** `YYYY-MM-DD`. */
  releaseDate: string | null;
  coverUrl: string | null;
  kind: ArtistReleaseKind;
  explicit: boolean;
  /** In disc and position order. */
  tracks: CatalogTrack[];
}

export interface CatalogRelease {
  /** The edition the server's folding elects: the one to open and to fetch. */
  deezerId: string;
  kind: ArtistReleaseKind;
  title: string;
  releaseDate: string | null;
  coverUrl: string | null;
  explicit: boolean;
  upcoming: boolean;
}

/** A catalog artist's own page; {@link CatalogArtist} is a candidate for a library artist. */
export interface CatalogArtistProfile {
  deezerId: string;
  name: string;
  pictureUrl: string | null;
  fans: number;
  albumCount: number;
  topTracks: CatalogTrack[];
  /** Newest first, folded like the library artist page's discography. */
  releases: CatalogRelease[];
  /** The catalog could not list the releases just now: not an artist with none. */
  releasesUnavailable: boolean;
}

export interface CatalogFullSong {
  youTubeVideoId: string;
  videoTitle: string;
  durationMs: number | null;
}

/**
 * At most 4 artists, 8 albums and 25 tracks. Pass a signal to drop a search a newer one replaced.
 */
export async function searchCatalog(q: string, signal?: AbortSignal): Promise<CatalogSearchResult> {
  return requestJson<CatalogSearchResult>(`/api/catalog/search?q=${encodeURIComponent(q)}`, {
    signal
  });
}

export async function fetchCatalogAlbum(
  deezerId: string,
  signal?: AbortSignal
): Promise<CatalogAlbum> {
  return requestJson<CatalogAlbum>(`/api/catalog/albums/${encodeURIComponent(deezerId)}`, {
    signal
  });
}

export async function fetchCatalogArtist(
  deezerId: string,
  signal?: AbortSignal
): Promise<CatalogArtistProfile> {
  return requestJson<CatalogArtistProfile>(`/api/catalog/artists/${encodeURIComponent(deezerId)}`, {
    signal
  });
}

/** An `<audio>` source: the 30-second clip. */
export function catalogPreviewUrl(deezerId: string): string {
  return `${API_PREFIX}/api/catalog/preview/${encodeURIComponent(deezerId)}`;
}

/** An `<audio>` source: the whole song. Only after {@link resolveCatalogFullSong} succeeded. */
/** Finds the YouTube audio for a catalog track (about 4 s cold, instant once warm). */
export async function resolveCatalogFullSong(deezerId: string): Promise<CatalogFullSong> {
  return requestJson<CatalogFullSong>(`/api/catalog/full/${encodeURIComponent(deezerId)}/resolve`);
}

// ── Discover (Spotify's own playlists, from the Spotify Playlist Archive) ─────
// Spotify's API blocks editorial playlists for personal apps, so the browse and search catalog is the
// public Spotify Playlist Archive (a daily snapshot). Subscribing routes through the existing wishlist
// source pipeline (see addWishlistSource with type "SpotifyArchivePlaylist").

export interface DiscoverPlaylistSummary {
  id: string;
  title: string;
  description: string | null;
  coverUrl: string | null;
  /** Null in the browse grid (the archive's index carries no count); the detail view has it. */
  trackCount: number | null;
  followers: number;
  creatorName: string | null;
  /** True when the user already subscribes to this playlist (a wishlist source exists). */
  subscribed: boolean;
  /** The wishlist source id when subscribed — needed to unsubscribe / toggle auto-sync. */
  sourceId: number | null;
  /** The source's auto-sync flag when subscribed; null when not subscribed. */
  autoSync: boolean | null;
}

export interface DiscoverTrack {
  spotifyTrackId: string;
  title: string;
  artist: string;
  album: string | null;
  durationMs: number | null;
  inLibrary: boolean;
  inWishlist: boolean;
}

export interface DiscoverPlaylistDetail {
  playlist: DiscoverPlaylistSummary;
  tracks: DiscoverTrack[];
}

export type DiscoverResolveProvider = 'deezer' | 'spotify' | 'spotifyArchive' | 'youtube';

export interface DiscoverResolveResult {
  provider: DiscoverResolveProvider;
  playlistId: string;
  title: string;
  coverUrl: string | null;
  /** For a YouTube playlist, the number of videos. */
  trackCount: number;
  subscribed: boolean;
}

export async function fetchDiscoverPlaylists(
  params: { search?: string; limit?: number } = {}
): Promise<{ playlists: DiscoverPlaylistSummary[] }> {
  const query = new URLSearchParams();
  if (params.search) query.set('search', params.search);
  if (params.limit != null) query.set('limit', String(params.limit));
  const qs = query.toString();
  return requestJson<{ playlists: DiscoverPlaylistSummary[] }>(
    `/api/discover/playlists${qs ? `?${qs}` : ''}`
  );
}

export async function fetchDiscoverPlaylist(id: string): Promise<DiscoverPlaylistDetail> {
  return requestJson<DiscoverPlaylistDetail>(`/api/discover/playlists/${encodeURIComponent(id)}`);
}

export async function resolveDiscoverUrl(url: string): Promise<DiscoverResolveResult> {
  return requestJson<DiscoverResolveResult>('/api/discover/resolve', {
    method: 'POST',
    body: JSON.stringify({ url })
  });
}

// ── Soulseek & library sync API ───────────────────────────────────────────────

export type SyncMode = 'Off' | 'Push' | 'Receive';

/** Outbox rollup for Push mode — how many tracks sit in each sync state. */
export interface SyncOutboxCounts {
  pending: number;
  uploading: number;
  synced: number;
  skippedRemoteBetter: number;
  failed: number;
}

export interface SyncStatus {
  mode: SyncMode;
  receiveConfigured: boolean;
  pushConfigured: boolean;
  outbox: SyncOutboxCounts;
}

export interface SoulseekStatus {
  configured: boolean;
  connected: boolean;
  version?: string | null;
}

export type SoulseekUpgradeStatus =
  | 'Queued'
  | 'Searching'
  | 'Downloading'
  | 'AwaitingIngest'
  | 'Completed'
  | 'NotFound'
  | 'Failed'
  | 'Cancelled'
  /** A provider was unreachable and nothing after it had a better copy; the sweep retries soon. */
  | 'Deferred';

/** Target one song by id, or a whole album by artist + album. */
export interface SoulseekUpgradeRequest {
  songId?: number;
  artist?: string;
  album?: string;
}

export interface SoulseekUpgradeResult {
  queued: number;
  skippedActive: number;
}

/** Per-track sync state surfaced on the enrichment detail (Push deployments only). */
export interface TrackSyncView {
  status: 'Pending' | 'Uploading' | 'Synced' | 'SkippedRemoteBetter' | 'Failed';
  attempts: number;
  lastError?: string | null;
  remoteQualityScore?: number | null;
  updatedAtUtc: string;
}

/** The song's latest Soulseek quality-upgrade attempt, surfaced on the enrichment detail. */
export interface SongUpgradeView {
  id: number;
  status: SoulseekUpgradeStatus;
  active: boolean;
  candidateInfoJson?: string | null;
  error?: string | null;
  updatedAtUtc: string;
}

export const sync = {
  getStatus(): Promise<SyncStatus> {
    return requestJson<SyncStatus>('/api/sync/status');
  }
};

export const soulseek = {
  getStatus(): Promise<SoulseekStatus> {
    return requestJson<SoulseekStatus>('/api/soulseek/status');
  },
  requestUpgrade(body: SoulseekUpgradeRequest): Promise<SoulseekUpgradeResult> {
    return requestJson<SoulseekUpgradeResult>('/api/soulseek/upgrades', {
      method: 'POST',
      body: JSON.stringify(body)
    });
  }
};

// ---------------------------------------------------------------------------
// Exported playlists API (Spotify Liked Songs + playlists → on-disk .m3u8)
// ---------------------------------------------------------------------------

export type ExportedPlaylistKind = 'LikedSongs' | 'Playlist';

// One of the owner's Spotify collections (Liked Songs or a playlist). Export is opt-in: `subscribed`
// is false until the owner adds it, at which point coverage fields (matched/filePath/lastGenerated)
// are populated by the export run. `id` is the subscription row id (null when not subscribed).
export interface PlaylistCollection {
  id: number | null;
  kind: ExportedPlaylistKind;
  spotifyPlaylistId?: string | null;
  name: string;
  imageUrl?: string | null;
  ownerName?: string | null;
  spotifyTrackTotal: number;
  subscribed: boolean;
  matchedTrackCount: number;
  filePath?: string | null;
  lastGeneratedAtUtc?: string | null;
}

export interface PlaylistCollectionsResponse {
  spotifyConnected: boolean;
  /** Not connected because Spotify ended the login, rather than never set up. */
  spotifyReconnectNeeded: boolean;
  spotifyError?: string | null;
  collections: PlaylistCollection[];
}

export async function fetchPlaylistCollections(): Promise<PlaylistCollectionsResponse> {
  return requestJson<PlaylistCollectionsResponse>('/api/playlist-sync');
}

export interface PlaylistExportQueued {
  queued: boolean;
  /** The server's clock when it took the request; an export stamped later includes it. */
  requestedAtUtc: string;
}

export async function subscribePlaylist(input: {
  kind: ExportedPlaylistKind;
  spotifyPlaylistId?: string | null;
  name: string;
}): Promise<{ id: number; subscribed: boolean } & PlaylistExportQueued> {
  return requestJson('/api/playlist-sync/subscribe', {
    method: 'POST',
    body: JSON.stringify(input)
  });
}

export async function unsubscribePlaylist(id: number): Promise<{ message: string }> {
  return requestJson(`/api/playlist-sync/${id}`, { method: 'DELETE' });
}

export async function regenerateExportedPlaylists(): Promise<PlaylistExportQueued> {
  return requestJson<PlaylistExportQueued>('/api/playlist-sync/regenerate', { method: 'POST' });
}

// ---------------------------------------------------------------------------
// Playlists API (MusicHoarder's own playlists, and one per collected Spotify/Deezer/YouTube playlist)
// ---------------------------------------------------------------------------

export async function previewPlaylistImport(file: File): Promise<PlaylistImportPreview> {
  const form = new FormData();
  form.append('file', file, file.name);
  return requestJson<PlaylistImportPreview>('/api/playlists/import/preview', {
    method: 'POST',
    body: form
  });
}

// ---------------------------------------------------------------------------
// Auth API
// ---------------------------------------------------------------------------

/** Rename the signed-in account. Pass null to clear the name (UI falls back to the email). */
export async function updateDisplayName(displayName: string | null): Promise<AuthMe> {
  return requestJson<AuthMe>(`/api/auth/me`, {
    method: 'PATCH',
    body: JSON.stringify({ displayName })
  });
}

export type UpdateAccountPasswordResult =
  | { ok: true; hasPassword: true; revokedOtherSessions: number }
  | { ok: false; code: string; status: number };

/** Set a first local password or rotate an existing one for the signed-in account. */
export async function setAccountPassword(input: {
  currentPassword?: string | null;
  newPassword: string;
  revokeOtherSessions?: boolean;
}): Promise<UpdateAccountPasswordResult> {
  const response = await fetch(`${API_PREFIX}/api/auth/password`, {
    method: 'PUT',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({
      currentPassword: input.currentPassword ?? null,
      newPassword: input.newPassword,
      revokeOtherSessions: input.revokeOtherSessions ?? false
    }),
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as {
    error?: string;
    revokedOtherSessions?: number;
  };
  if (response.ok) {
    return {
      ok: true,
      hasPassword: true,
      revokedOtherSessions: body.revokedOtherSessions ?? 0
    };
  }
  return {
    ok: false,
    code: body.error ?? 'password_update_failed',
    status: response.status
  };
}

export type RemoveAccountPasswordResult =
  | { ok: true; hasPassword: false }
  | { ok: false; code: string; status: number };

/** Remove the signed-in account's local password (requires a passkey or configured email fallback). */
export async function removeAccountPassword(
  currentPassword: string
): Promise<RemoveAccountPasswordResult> {
  const response = await fetch(`${API_PREFIX}/api/auth/password`, {
    method: 'DELETE',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ currentPassword: currentPassword || null }),
    cache: 'no-store'
  });
  if (response.ok) {
    return { ok: true, hasPassword: false };
  }
  const body = (await response.json().catch(() => ({}))) as { error?: string };
  return {
    ok: false,
    code: body.error ?? 'password_remove_failed',
    status: response.status
  };
}

/** Whether the signed-in account asked to be deleted. `onlyAdmin`: no request is taken from them. */
export interface DeletionRequestState {
  requestedAtUtc: string | null;
  onlyAdmin: boolean;
}

export async function fetchDeletionRequest(): Promise<DeletionRequestState> {
  return requestJson<DeletionRequestState>('/api/auth/deletion-request');
}

/**
 * Ask an administrator to delete the signed-in account. Asking again keeps the first date. `account`
 * is the one the page shows: the server refuses when another tab has switched to a different one.
 */
export async function requestAccountDeletion(account: string): Promise<DeletionRequestState> {
  return requestJson<DeletionRequestState>(deletionRequestPath(account), { method: 'POST' });
}

export async function withdrawDeletionRequest(account: string): Promise<DeletionRequestState> {
  return requestJson<DeletionRequestState>(deletionRequestPath(account), { method: 'DELETE' });
}

function deletionRequestPath(account: string): string {
  return `/api/auth/deletion-request?account=${encodeURIComponent(account)}`;
}

/** One signed-in account in this browser, as reported by the account switcher. */
export interface AccountView {
  userId: string;
  email: string;
  role: AuthRole;
  displayName: string | null;
  isActive: boolean;
}

export interface SignOutResult {
  /** The parked account promoted to active by the logout, or null when none was left. */
  fallback: AccountView | null;
}

export async function signOut(allSessions = false): Promise<SignOutResult> {
  const response = await fetch(`${API_PREFIX}/api/auth/logout${allSessions ? '?all=true' : ''}`, {
    method: 'POST',
    cache: 'no-store'
  });
  await throwIfFailed('/api/auth/logout', response);
  const body = (await response.json().catch(() => ({}))) as { fallback?: AccountView | null };
  return { fallback: body.fallback ?? null };
}

/** Accounts remembered in this browser: the active one first, then parked ones by recency. */
export async function listAccounts(): Promise<AccountView[]> {
  const response = await fetch(`${API_PREFIX}/api/auth/accounts`, { cache: 'no-store' });
  await throwIfFailed('/api/auth/accounts', response);
  const body = (await response.json()) as { accounts: AccountView[] };
  return body.accounts;
}

/**
 * Makes a parked account the active one. Returns null when the account is no longer switchable
 * (its parked session expired or was revoked) — the server prunes it in that case.
 */
export async function switchAccount(userId: string): Promise<AccountView | null> {
  const response = await fetch(`${API_PREFIX}/api/auth/switch`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ userId }),
    cache: 'no-store'
  });
  if (response.status === 404) return null;
  await throwIfFailed('/api/auth/switch', response);
  const body = (await response.json()) as { user: AccountView };
  return body.user;
}

export async function signInAsDemo(): Promise<void> {
  return requestVoid('/api/auth/demo-login', { method: 'POST' });
}

// ---------------------------------------------------------------------------
// Passkey (WebAuthn) API
// ---------------------------------------------------------------------------

export interface PasskeyView {
  id: string;
  displayName: string;
  aaGuid: string;
  createdAtUtc: string;
  lastUsedAtUtc: string | null;
}

const WEBAUTHN_PREFIX = `${API_PREFIX}/api/auth/webauthn`;

/** Enrolls a new passkey for the signed-in owner. Runs the full begin → ceremony → complete flow. */
export async function registerPasskey(displayName: string): Promise<PasskeyView> {
  const beginRes = await fetch(`${WEBAUTHN_PREFIX}/register/begin`, {
    method: 'POST',
    cache: 'no-store'
  });
  await throwIfFailed(
    '/api/auth/webauthn/register/begin',
    beginRes,
    'Could not start passkey registration. Try again in a moment.'
  );
  const options = (await beginRes.json()) as Record<string, unknown>;

  const attestation = await createPasskey(options);

  const completeRes = await fetch(`${WEBAUTHN_PREFIX}/register/complete`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ attestation, displayName }),
    cache: 'no-store'
  });
  if (!completeRes.ok) {
    const rawText = await completeRes.text().catch(() => '');
    let errorCode: string | null = null;
    try {
      const body = JSON.parse(rawText) as { error?: unknown };
      if (typeof body.error === 'string') errorCode = body.error;
    } catch {
      // ignore parse errors
    }
    throw new ApiError(
      errorCode === 'verification_failed'
        ? 'Passkey could not be verified.'
        : 'Passkey registration failed.',
      errorCode,
      completeRes.status,
      { path: '/api/auth/webauthn/register/complete', detail: rawText || null }
    );
  }
  return (await completeRes.json()) as PasskeyView;
}

/**
 * Brings the password manager in line with this account's passkeys and name (WebAuthn Signal
 * API). A hint only: it does nothing where unsupported and never throws.
 */
export async function syncPasskeysWithPasswordManager(): Promise<void> {
  try {
    const response = await fetch(`${WEBAUTHN_PREFIX}/credentials/signal`, { cache: 'no-store' });
    if (!response.ok) return;
    await signalAccountPasskeys((await response.json()) as PasskeySignalInfo);
  } catch {
    // Nothing for the person to act on.
  }
}

export async function listPasskeys(): Promise<PasskeyView[]> {
  const response = await fetch(`${WEBAUTHN_PREFIX}/credentials`, { cache: 'no-store' });
  await throwIfFailed(
    '/api/auth/webauthn/credentials',
    response,
    'Could not load your passkeys. Try again in a moment.'
  );
  return (await response.json()) as PasskeyView[];
}

export async function deletePasskey(id: string): Promise<void> {
  return requestVoid(
    `/api/auth/webauthn/credentials/${encodeURIComponent(id)}`,
    { method: 'DELETE' },
    'Could not remove this passkey. Try again in a moment.'
  );
}

// ---------------------------------------------------------------------------
// Settings API
// ---------------------------------------------------------------------------

export interface SettingsUpdateRequest {
  providers?: Partial<SettingsProvidersView>;
  qualityGrading?: { enabled?: boolean };
  downloads?: {
    autoDownload?: boolean;
    albumCompletion?: boolean;
    releaseStagedSources?: boolean;
    autoDownloadMusicVideos?: boolean;
  };
  lyricsTranscription?: { autoSync?: boolean };
}

export async function updateSettings(update: SettingsUpdateRequest): Promise<void> {
  await requestJson<unknown>('/api/settings', {
    method: 'PUT',
    body: JSON.stringify(update)
  });
}

export interface ProviderModuleDto {
  id: string;
  category: string;
  displayName: string;
  description: string;
  enabled: boolean;
  defaultEnabled: boolean;
  enabledOverridden: boolean;
  priority: number;
  defaultPriority: number;
  priorityOverridden: boolean;
  supportsOrdering: boolean;
  ready: boolean;
  readinessReason: string | null;
  settingsTab?: string | null;
  settingsGroup?: string | null;
  updatedAtUtc: string | null;
}

export interface ProviderCategoryDto {
  id: string;
  label: string;
  description: string;
  supportsOrdering: boolean;
  providers: ProviderModuleDto[];
}

export interface ProviderCatalogResponse {
  categories: ProviderCategoryDto[];
}

export async function fetchProviderModules(): Promise<ProviderCatalogResponse> {
  return requestJson<ProviderCatalogResponse>('/api/settings/providers');
}

export async function updateProviderModule(
  id: string,
  enabled: boolean | null
): Promise<ProviderModuleDto> {
  return requestJson<ProviderModuleDto>(`/api/settings/providers/${encodeURIComponent(id)}`, {
    method: 'PUT',
    body: JSON.stringify({ enabled })
  });
}

export async function reorderProviderCategory(
  category: string,
  order: string[]
): Promise<ProviderCategoryDto> {
  return requestJson<ProviderCategoryDto>(
    `/api/settings/providers/categories/${encodeURIComponent(category)}/order`,
    {
      method: 'PUT',
      body: JSON.stringify({ order })
    }
  );
}

export async function resetProviderCategory(category: string): Promise<ProviderCategoryDto> {
  return requestJson<ProviderCategoryDto>(
    `/api/settings/providers/categories/${encodeURIComponent(category)}/reset`,
    {
      method: 'POST'
    }
  );
}

export type YouTubeSignInState = 'signedIn' | 'signedOut' | 'unknown';

export interface YouTubeCookieCheck {
  state: YouTubeSignInState;
  checkedAtUtc: string;
  accountName: string | null;
  channelHandle: string | null;
  email: string | null;
  /** Why the check could not tell (state `unknown`). */
  error: string | null;
}

/** Where yt-dlp's YouTube cookies come from and how healthy they are. Never carries a cookie value. */
export interface YouTubeCookieStatus {
  /** `uploaded` (Settings), `file` (the server's configured cookies file) or `none`. */
  source: 'uploaded' | 'file' | 'none';
  uploadedAtUtc: string | null;
  refreshedAtUtc: string | null;
  fileModifiedAtUtc: string | null;
  cookieCount: number;
  /** The earliest expiry among the sign-in cookies; null when they all last only for the session. */
  signInExpiresAtUtc: string | null;
  hasSignIn: boolean;
  /** Null when there are no cookies to check. */
  check: YouTubeCookieCheck | null;
}

export async function fetchYouTubeCookies(): Promise<YouTubeCookieStatus> {
  return requestJson<YouTubeCookieStatus>('/api/settings/youtube-cookies');
}

/** Asks YouTube again, skipping the server's 15-minute cache. */
export async function checkYouTubeCookies(): Promise<YouTubeCookieStatus> {
  return requestJson<YouTubeCookieStatus>('/api/settings/youtube-cookies/check', {
    method: 'POST'
  });
}

/** Rejects with an {@link ApiError} whose message says why the cookies were refused. */
export async function replaceYouTubeCookies(content: string): Promise<YouTubeCookieStatus> {
  return requestJson<YouTubeCookieStatus>('/api/settings/youtube-cookies', {
    method: 'PUT',
    body: JSON.stringify({ content })
  });
}

export async function removeYouTubeCookies(): Promise<YouTubeCookieStatus> {
  return requestJson<YouTubeCookieStatus>('/api/settings/youtube-cookies', { method: 'DELETE' });
}

/** Enrichment-review queue filter: songs still needing a human, or already matched. */
export type ReviewQueueFilter = 'needsreview' | 'matched';

/** Fetch songs for the Provenance & review queue by enrichment status. */
export async function fetchReviewQueue(filter: ReviewQueueFilter): Promise<ReviewQueueSong[]> {
  const result = await requestJson<SongsResponse>(`/songs?enrichmentStatus=${filter}`);
  const originals = result.originalTags ?? {};
  return (result.songs ?? []).map((song) => {
    const tags = originals[song.id];
    return tags
      ? {
          ...song,
          originalTitle: tags.title,
          originalArtist: tags.artist,
          originalAlbum: tags.album
        }
      : song;
  });
}

// ── Duplicates (acoustic + metadata clusters) ──────────────────────────────────

/** How confident the server is that a member/group really is the same recording. */
export type DuplicateConfidence = 'confirmed' | 'suspected';

/** One file inside a duplicate cluster, with its match evidence. */
export interface DuplicateMember {
  id: number;
  sourcePath: string;
  fileName: string;
  extension?: string | null;
  fileSizeBytes: number;
  artist?: string | null;
  albumArtist?: string | null;
  album?: string | null;
  title?: string | null;
  year?: number | null;
  trackNumber?: number | null;
  durationSeconds?: number | null;
  bitrate?: number | null;
  /** The first characters of the file's fingerprint; null when it was never fingerprinted. */
  fingerprintStart?: string | null;
  isDuplicate: boolean;
  duplicateOfId?: number | null;
  enrichmentStatus?: string | number | null;
  destinationPath?: string | null;
  /** True when this copy was already built to the destination library. */
  isBuilt: boolean;
  /** True for the server-elected keeper of the cluster. */
  isKeeper: boolean;
  /** True when the user manually pinned this copy as the keeper. */
  isPinned: boolean;
  confidence: DuplicateConfidence;
  /** Match evidence: exact-fingerprint | fingerprint-similarity | acoustid | isrc | metadata. */
  reasons: string[];
  /** Chromaprint similarity in [0,1] when the audio was compared; null otherwise. */
  similarity?: number | null;
  /** Server-computed keep-priority (codec tier dominates, bitrate breaks ties). */
  qualityScore: number;
}

export interface DuplicateGroup {
  /** Stable cluster id (the lowest song id in the cluster). */
  groupId: number;
  confidence: DuplicateConfidence;
  keeper: DuplicateMember;
  /** All cluster members, keeper first (server-ranked). */
  members: DuplicateMember[];
}

export interface DuplicatesResponse {
  totalDuplicates: number;
  groups: number;
  duplicateGroups: DuplicateGroup[];
}

/** Duplicate clusters (confirmed + suspected) with keeper election and per-member evidence. */
export async function fetchDuplicates(): Promise<DuplicatesResponse> {
  return requestJson<DuplicatesResponse>('/api/library/duplicates');
}

export interface DuplicateSongStateSnapshot {
  songId: number;
  isDuplicate: boolean;
  duplicateOfId: number | null;
  duplicateFlaggedBy: string | number;
  duplicateKeeperPinnedAtUtc: string | null;
}

export interface DuplicateResolveResponse {
  keeperId: number;
  loserIds: number[];
  previousStates: DuplicateSongStateSnapshot[];
}

export interface DuplicateLinkPair {
  songIdLow: number;
  songIdHigh: number;
}

export interface DuplicateDismissResponse {
  dismissedSongIds: number[];
  restoredActiveLinks: DuplicateLinkPair[];
  removeCreatedLinks: DuplicateLinkPair[];
  previousSongStates: DuplicateSongStateSnapshot[];
}

export interface DuplicateUndismissRequest {
  restoredActiveLinks: DuplicateLinkPair[];
  removeCreatedLinks: DuplicateLinkPair[];
  previousSongStates: DuplicateSongStateSnapshot[];
}

/** Choose the keeper of a cluster; the choice is pinned across detection re-runs. */
export async function resolveDuplicates(
  keeperId: number,
  loserIds: number[]
): Promise<DuplicateResolveResponse> {
  return requestJson<DuplicateResolveResponse>('/api/library/duplicates/resolve', {
    method: 'POST',
    body: JSON.stringify({ keeperId, loserIds })
  });
}

/** Undo a prior duplicate resolution using the snapshot returned by resolveDuplicates. */
export async function unresolveDuplicates(
  previousStates: DuplicateSongStateSnapshot[]
): Promise<void> {
  await requestJson<unknown>('/api/library/duplicates/unresolve', {
    method: 'POST',
    body: JSON.stringify({ previousStates })
  });
}

/** Mark songs as NOT duplicates of each other; persists across detection re-runs. */
export async function dismissDuplicates(songIds: number[]): Promise<DuplicateDismissResponse> {
  return requestJson<DuplicateDismissResponse>('/api/library/duplicates/dismiss', {
    method: 'POST',
    body: JSON.stringify({ songIds })
  });
}

/** Undo a prior duplicate dismissal using the snapshot returned by dismissDuplicates. */
export async function undismissDuplicates(payload: DuplicateUndismissRequest): Promise<void> {
  await requestJson<unknown>('/api/library/duplicates/undismiss', {
    method: 'POST',
    body: JSON.stringify(payload)
  });
}

// ── Artist dedup (variant spellings + combined credits) ────────────────────────

export interface ArtistNameStat {
  name: string;
  songCount: number;
  musicBrainzIds: string[];
}

export interface ArtistDuplicateCluster {
  suggestedCanonical: string;
  variants: ArtistNameStat[];
  /** Why these clustered: "same name after normalization" | "same MusicBrainz artist id" | "similar spelling". */
  evidence: string[];
}

/**
 * A credit naming several artists that is registered as one: the track credit of songs with no
 * discrete Artists list ("A & B"), or the album artist of songs ("Hef met Jayh").
 */
export interface CombinedCreditCandidate {
  credit: string;
  /** The artists it splits into; `parts[0]` is the lead. */
  parts: string[];
  /** Distinct tracks a split changes. */
  songCount: number;
  /** Of those, the tracks whose album artist is the credit — a split files them under the lead.
   *  Optional: an older server does not send it. */
  albumArtistSongCount?: number;
}

export interface ArtistDuplicateReport {
  clusters: ArtistDuplicateCluster[];
  combinedCredits: CombinedCreditCandidate[];
}

export interface ArtistMergeResult {
  songsUpdated: number;
  songsRequeued: number;
  aliasesStored: number;
}

/** Clusters of artist-name spellings that likely refer to the same artist. */
export async function fetchArtistDuplicates(): Promise<ArtistDuplicateReport> {
  return requestJson<ArtistDuplicateReport>('/api/library/artists/duplicates');
}

/** Merge variant spellings onto a canonical artist name (rewrites tags, re-queues built files). */
export async function mergeArtists(
  canonicalName: string,
  variantNames: string[]
): Promise<ArtistMergeResult> {
  return requestJson<ArtistMergeResult>('/api/library/artists/merge', {
    method: 'POST',
    body: JSON.stringify({ canonicalName, variantNames })
  });
}

/**
 * Split a combined credit ("A & B", "Hef met Jayh"): backfills blank discrete Artists lists with its
 * artists and moves an album artist equal to the credit to the lead; built files are re-tagged.
 */
export async function splitArtistCredit(
  creditName: string
): Promise<{ songsUpdated: number; songsRequeued: number }> {
  return requestJson('/api/library/artists/split-credit', {
    method: 'POST',
    body: JSON.stringify({ creditName })
  });
}

/** Mark artist-name spellings as NOT the same artist; persists across detections. */
export async function dismissArtistDuplicates(names: string[]): Promise<void> {
  await requestJson<unknown>('/api/library/artists/dismiss', {
    method: 'POST',
    body: JSON.stringify({ names })
  });
}

// ── Album dedup (split groups + near-duplicate pairs) ──────────────────────────

export interface AlbumSplitGroup {
  artistKey: string;
  albumKey: string;
  memberCount: number;
  membersNeedingCorrection: number;
  distinctReleaseIds: string[];
  distinctFolders: string[];
  electedIdentity: {
    album?: string | null;
    albumArtist?: string | null;
    year?: number | null;
    musicBrainzReleaseId?: string | null;
  };
}

export interface AlbumDuplicatePair {
  artistKey: string;
  artistDisplay: string;
  albumA: string;
  songCountA: number;
  albumB: string;
  songCountB: number;
  fuzzyRatio?: number | null;
  /** "same title after normalization" | "similar title" */
  evidence: string;
}

/** Dry-run report of split albums (tracks of one logical album disagreeing on identity). */
export async function fetchSplitAlbums(): Promise<{ count: number; groups: AlbumSplitGroup[] }> {
  return requestJson('/api/enrichment/split-albums');
}

/** Run the split-album self-heal now (same pass the builder runs when idle). */
export async function healSplitAlbums(): Promise<{
  groupsHealed: number;
  songsCorrected: number;
  songsRequeued: number;
}> {
  return requestJson('/api/enrichment/split-albums/heal', { method: 'POST' });
}

/** Near-duplicate album pairs the exact grouping key misses ("The Blueprint 3" vs "Blueprint 3"). */
export async function fetchAlbumDuplicates(): Promise<{
  count: number;
  pairs: AlbumDuplicatePair[];
}> {
  return requestJson('/api/library/albums/duplicates');
}

/** Rewrite mergeAlbum's spelling onto keepAlbum so both halves share one grouping key. */
export async function mergeAlbums(
  artist: string,
  keepAlbum: string,
  mergeAlbum: string
): Promise<void> {
  await requestJson<unknown>('/api/library/albums/merge', {
    method: 'POST',
    body: JSON.stringify({ artist, keepAlbum, mergeAlbum })
  });
}

/** Mark two album titles as NOT the same album; persists across detections. */
export async function dismissAlbumDuplicates(
  artist: string,
  albumA: string,
  albumB: string
): Promise<void> {
  await requestJson<unknown>('/api/library/albums/dismiss', {
    method: 'POST',
    body: JSON.stringify({ artist, albumA, albumB })
  });
}

// ── Dedup action history (merges / splits / heals, with revert) ────────────────

export interface DedupAction {
  /** artist-merge | album-merge | artist-credit-split | album-identity-heal */
  source: string;
  createdAtUtc: string;
  /** Stable batch id for revert calls. */
  batchTicks: number;
  songCount: number;
  changeCount: number;
  /** Human labels like `AlbumArtist → "Kanye West" (348 songs)`. */
  highlights: string[];
  reverted: boolean;
  revertible: boolean;
}

/** Recent dedup actions, newest first (reconstructed from the metadata-change audit log). */
export async function fetchDedupActions(): Promise<{ count: number; actions: DedupAction[] }> {
  return requestJson('/api/library/dedup/actions');
}

/** Revert one dedup action: restores old values and re-queues built files for re-tag. */
export async function revertDedupAction(source: string, batchTicks: number): Promise<void> {
  await requestJson<unknown>('/api/library/dedup/actions/revert', {
    method: 'POST',
    body: JSON.stringify({ source, batchTicks })
  });
}

// ── Enrichment detail (candidate matches) ──────────────────────────────────────

export interface EnrichmentCandidate {
  title?: string | null;
  artist?: string | null;
  albumArtist?: string | null;
  album?: string | null;
  year?: number | null;
  trackNumber?: number | null;
  discNumber?: number | null;
  genre?: string | null;
  isrc?: string | null;
  musicBrainzId?: string | null;
  musicBrainzReleaseId?: string | null;
  spotifyId?: string | null;
  acoustIdTrackId?: string | null;
  matchedBy?: string | null;
  matchConfidence?: number | null;
  matchWarnings?: string[] | null;
  recommendedStatus?: string | null;
}

export interface ProviderAttempt {
  provider: string;
  status: string;
  attemptedAtUtc: string;
  retryAfterUtc?: string | null;
  nextRetryAfterUtc?: string | null;
  error?: string | null;
  /** The term the provider searched (resolved artist/title, or tracker title-only). Null for AcoustID. */
  searchQuery?: string | null;
  candidate: EnrichmentCandidate | null;
}

/** One changed field in the before→after diff. `source`/`current` are scalars. */
export interface MetadataDiffEntry {
  field: string;
  source?: string | number | null;
  current?: string | number | null;
}

/** A field-level entry from the song's metadata change history (powers the timeline). */
export interface ChangeLogEntry {
  id: number;
  field: string;
  oldValue?: string | null;
  newValue?: string | null;
  source?: string | null;
  confidence?: number | null;
  createdAtUtc: string;
  appliedAtUtc?: string | null;
  revertedAtUtc?: string | null;
  applied: boolean;
  proposed: boolean;
}

export interface EnrichmentDetail {
  id: number;
  /** The track's full Chromaprint fingerprint, when it has one. */
  fingerprint?: string | null;
  fileName: string;
  sourcePath: string;
  destinationPath?: string | null;
  enrichmentStatus: string;
  isManuallyApproved?: boolean;
  manuallyApprovedAtUtc?: string | null;
  matchedBy?: string | null;
  matchConfidence?: number | null;
  matchWarnings?: string[] | null;
  enrichmentError?: string | null;
  /** When the scanner (re)indexed the file: the pipeline timeline's first stamp. */
  indexedAtUtc?: string | null;
  /** When the track was copied and tagged into the library; null until built. */
  libraryBuiltAtUtc?: string | null;
  /** Now Playing's Details rows. */
  composer?: string | null;
  copyright?: string | null;
  catalogNumber?: string | null;
  /** Album barcode / UPC. */
  upc?: string | null;
  originalMetadataCaptured: boolean;
  source: EnrichmentCandidate | null;
  current: EnrichmentCandidate;
  diff: MetadataDiffEntry[];
  providerAttempts: ProviderAttempt[];
  changeLog: ChangeLogEntry[];
  /** Push-mode sync state for this track; null when sync is off or the track has no outbox row. */
  trackSync?: TrackSyncView | null;
  /** Latest Soulseek quality-upgrade attempt; null when none has been requested. */
  upgrade?: SongUpgradeView | null;
}

export async function fetchEnrichmentDetail(songId: number): Promise<EnrichmentDetail> {
  return requestJson<EnrichmentDetail>(`/songs/${songId}/enrichment-detail`);
}

/* ------------------------------------------------------------------ *
 * AI quality grading
 * ------------------------------------------------------------------ */

export type QualityVerdict = 'Excellent' | 'Good' | 'Questionable' | 'Wrong' | 'Ungradeable';

export interface QualityIssue {
  code: string;
  severity: string;
  detail?: string | null;
}

export interface QualityVerdictCounts {
  excellent: number;
  good: number;
  questionable: number;
  wrong: number;
  ungradeable: number;
}

export interface QualityRollupView {
  graded: number;
  averageScore: number | null;
  verdicts: QualityVerdictCounts;
  topIssues: { code: string; count: number }[];
}

export interface QualityWorstOffender {
  songId: number;
  fileName: string;
  sourcePath: string;
  artist?: string | null;
  title?: string | null;
  album?: string | null;
  score: number;
  verdict: QualityVerdict;
  summary?: string | null;
  issues: QualityIssue[];
  enrichmentStatusAtGrade?: string | null;
  destinationPathPreview?: string | null;
  gradedAtUtc: string;
}

export interface QualityDirectoryRollup {
  directory: string;
  rollup: QualityRollupView;
  worstVerdict: QualityVerdict;
  wrongCount: number;
}

export interface QualityOverview {
  gradeableTotal: number;
  coverage: number;
  library: QualityRollupView;
  /** Auto-asked-for-review (NeedsReview at grade time). */
  flaggedCount: number;
  /** Auto-accepted (Matched) but graded Wrong/Questionable — the algorithm's blind spots. */
  silentFailureCount: number;
  /** Auto-accepted (Matched) and graded Excellent. */
  verifiedCleanCount: number;
  /** Graded songs whose prompt version or model changed since — surfaced, not auto-regraded. */
  outdatedCount: number;
  /**
   * Graded Wrong or Questionable, whatever the enrichment status — the Inbox's AI flagged queue,
   * counted with the same predicate as the "wrong-or-questionable" category, so the badge says
   * exactly what the queue lists.
   */
  aiFlaggedCount: number;
  /**
   * The 50 worst grades (Wrong, Questionable, Good, Excellent, then Ungradeable). A sample, not a
   * queue: the AI flagged queue is the "wrong-or-questionable" category, paged in full.
   */
  worstOffenders: QualityWorstOffender[];
  directories: QualityDirectoryRollup[];
}

/** Which workbench bucket a graded song falls into (mirrors the backend classifier). */
export type QualityBucketName = 'flagged' | 'silent' | 'verified' | 'other';

/** A graded song row for the AI-quality workbench master list. */
export interface QualitySongRow {
  songId: number;
  fileName: string;
  sourcePath: string;
  artist?: string | null;
  title?: string | null;
  album?: string | null;
  score: number;
  verdict: QualityVerdict;
  summary?: string | null;
  issues: QualityIssue[];
  enrichmentStatusAtGrade?: string | null;
  destinationPathPreview?: string | null;
  gradedAtUtc: string;
  bucket: QualityBucketName;
  isOutdated?: boolean;
}

/** Filter category for the workbench list: a bucket, a verdict, or "all". */
export type QualityCategory =
  | 'all'
  | 'flagged'
  | 'silent'
  | 'verified'
  | 'wrong'
  | 'questionable'
  | 'good'
  | 'excellent'
  | 'ungradeable'
  /**
   * The Inbox's AI flagged queue: Wrong or Questionable, any enrichment status. Not "flagged",
   * which is the NeedsReview-at-grade bucket.
   */
  | 'wrong-or-questionable';

export interface QualitySongsPage {
  total: number;
  skip: number;
  take: number;
  items: QualitySongRow[];
}

export async function fetchQualitySongs(
  category: QualityCategory = 'all',
  skip = 0,
  take = 200
): Promise<QualitySongsPage> {
  return requestJson<QualitySongsPage>(
    `/api/quality/songs?category=${encodeURIComponent(category)}&skip=${skip}&take=${take}`
  );
}

/** The server's cap on `take` for `/api/quality/songs`. */
const QUALITY_SONGS_MAX_TAKE = 500;

/**
 * Every item of a skip/take list, fetched page by page until the server's `total` is reached.
 * Advances by what each page returned and stops on an empty one, so a list that shrinks mid-walk
 * (or a `total` that overstates it) can never spin it. A list that shifts mid-walk can hand the
 * same row back twice; the first copy wins, as keyed lists need.
 */
export async function collectPages<T>(
  fetchPage: (skip: number, take: number) => Promise<{ total: number; items: T[] }>,
  pageSize: number,
  keyOf: (item: T) => unknown
): Promise<T[]> {
  const seen = new Set<unknown>();
  const items: T[] = [];
  let skip = 0;
  for (;;) {
    const page = await fetchPage(skip, pageSize);
    for (const item of page.items) {
      const key = keyOf(item);
      if (seen.has(key)) continue;
      seen.add(key);
      items.push(item);
    }
    skip += page.items.length;
    if (page.items.length === 0 || skip >= page.total) return items;
  }
}

/** A whole quality category, worst first (the server's order), rather than one page of it. */
export async function fetchAllQualitySongs(category: QualityCategory): Promise<QualitySongRow[]> {
  return collectPages(
    (skip, take) => fetchQualitySongs(category, skip, take),
    QUALITY_SONGS_MAX_TAKE,
    (row) => row.songId
  );
}

export interface SongQualityGradeView {
  songId: number;
  graded: boolean;
  score?: number;
  verdict?: QualityVerdict;
  summary?: string | null;
  issues?: QualityIssue[];
  model?: string | null;
  promptVersion?: number;
  enrichmentStatusAtGrade?: string | null;
  destinationPathPreview?: string | null;
  durationMs?: number | null;
  gradedAtUtc?: string;
  isOutdated?: boolean;
  historyCount?: number;
}

export interface QualityGradeResult {
  songId: number;
  outcome: string;
  score?: number | null;
  verdict?: QualityVerdict | null;
  summary?: string | null;
  issues: QualityIssue[];
  model?: string | null;
  destinationPathPreview?: string | null;
  durationMs?: number | null;
  gradedAtUtc?: string | null;
}

export async function fetchQualityOverview(signal?: AbortSignal): Promise<QualityOverview> {
  return requestJson<QualityOverview>('/api/quality/overview', { signal });
}

export async function fetchSongQualityGrade(songId: number): Promise<SongQualityGradeView> {
  return requestJson<SongQualityGradeView>(`/api/quality/songs/${songId}`);
}

export interface QualityGradeDismissResponse {
  songId: number;
  gradeId: number;
  dismissedAtUtc: string | null;
}

export async function gradeSong(songId: number): Promise<QualityGradeResult> {
  return requestJson<QualityGradeResult>(`/api/quality/songs/${songId}/grade`, { method: 'POST' });
}

export async function dismissQualitySongFlag(songId: number): Promise<QualityGradeDismissResponse> {
  return requestJson<QualityGradeDismissResponse>(`/api/quality/songs/${songId}/dismiss`, {
    method: 'POST'
  });
}

export async function undismissQualitySongFlag(
  songId: number
): Promise<QualityGradeDismissResponse> {
  return requestJson<QualityGradeDismissResponse>(`/api/quality/songs/${songId}/undismiss`, {
    method: 'POST'
  });
}

export async function gradeOutdatedSongs(): Promise<{ enqueued: number }> {
  return requestJson<{ enqueued: number }>('/api/quality/grade-outdated', { method: 'POST' });
}

export async function gradeAllSongs(): Promise<{ enqueued: number }> {
  return requestJson<{ enqueued: number }>('/api/quality/grade-all', { method: 'POST' });
}

export async function getBackgroundWork(signal?: AbortSignal): Promise<BackgroundWorkSummary> {
  return requestJson<BackgroundWorkSummary>('/api/background-work', { signal });
}

export async function getBackgroundJob(
  id: BackgroundJobId,
  signal?: AbortSignal
): Promise<BackgroundJobDetail> {
  return requestJson<BackgroundJobDetail>(`/api/background-work/${encodeURIComponent(id)}`, {
    signal
  });
}

/** Fetches a single song's grading dossier and copies the pretty-printed JSON to the clipboard. */
export async function copyQualitySongDossier(songId: number): Promise<void> {
  return copyJsonToClipboard(`/api/quality/export/songs/${songId}`);
}

// --- Pipeline performance snapshots (the version timeline) ---

export interface SnapshotAiBreakdown {
  excellent: number;
  good: number;
  questionable: number;
  wrong: number;
  ungradeable: number;
}

export interface SnapshotSummary {
  id: number;
  capturedAtUtc: string;
  trigger: string;
  triggerLabel?: string | null;
  version?: string | null;
  configHash: string;
  totalSongs: number;
  matched: number;
  needsReview: number;
  failed: number;
  pending: number;
  duplicates: number;
  buildDone: number;
  matchRate?: number | null;
  avgMatchConfidence?: number | null;
  providerMatched?: Record<string, number> | null;
  graded: number;
  avgAiScore?: number | null;
  ai: SnapshotAiBreakdown;
}

export interface SnapshotConfigDiffEntry {
  key: string;
  from?: string | null;
  to?: string | null;
}

export interface SnapshotDetail {
  summary: SnapshotSummary;
  config: unknown;
  previousSnapshotId?: number | null;
  configDiff: SnapshotConfigDiffEntry[];
}

export interface SnapshotSongState {
  status: string;
  confidence?: number | null;
  matchedBy?: string | null;
  aiScore?: number | null;
  aiVerdict?: string | null;
}

export interface SnapshotSongDiff {
  songId: number;
  artist?: string | null;
  title?: string | null;
  sourcePath?: string | null;
  fileName?: string | null;
  reasons: string[];
  from: SnapshotSongState;
  to: SnapshotSongState;
}

export interface SnapshotCompare {
  from: SnapshotSummary;
  to: SnapshotSummary;
  comparedSongs: number;
  regressedCount: number;
  improvedCount: number;
  regressed: SnapshotSongDiff[];
  improved: SnapshotSongDiff[];
}

export async function fetchSnapshots(): Promise<SnapshotSummary[]> {
  return requestJson<SnapshotSummary[]>('/api/snapshots');
}

export async function fetchSnapshot(id: number): Promise<SnapshotDetail> {
  return requestJson<SnapshotDetail>(`/api/snapshots/${id}`);
}

export async function fetchSnapshotCompare(from?: number, to?: number): Promise<SnapshotCompare> {
  const params = new URLSearchParams();
  if (from != null) params.set('from', String(from));
  if (to != null) params.set('to', String(to));
  const query = params.toString();
  return requestJson<SnapshotCompare>(`/api/snapshots/compare${query ? `?${query}` : ''}`);
}

export async function captureSnapshot(
  label?: string
): Promise<{ captured: boolean; reason?: string; snapshot?: SnapshotSummary }> {
  return requestJson('/api/snapshots', {
    method: 'POST',
    body: JSON.stringify({ label: label ?? null })
  });
}

// --- Library history (the activity feed) ---

/**
 * The filter buckets the feed slices by. Mirrors ActivityCategory on the API — a value the backend
 * adds and this union does not carry will fail to compile at the chip list and the icon map, which is
 * the point.
 */
export type HistoryCategory =
  | 'acquired'
  | 'enriched'
  | 'written'
  | 'lyrics'
  | 'video'
  | 'artwork'
  | 'listening'
  | 'sync'
  | 'curation'
  | 'pipeline';

/** Severity, sharing the timeline's vocabulary so both can be rendered the same way. */
export type HistoryTint = 'ok' | 'info' | 'warn' | 'err';

export interface HistoryRawChange {
  songId?: number | null;
  trackTitle?: string | null;
  field: string;
  oldValue?: string | null;
  newValue?: string | null;
  isAlbumIdentity: boolean;
  writtenAtUtc: string;
  /** Free text for entries that aren't a field diff — a provider name, an error, a reason. */
  detail?: string | null;
}

export interface HistorySummary {
  id: string;
  /**
   * Fine-grained event type, e.g. "downloaded" | "lyrics-timing-fixed" | "video-added". Open-ended
   * on purpose: each API source owns its own kinds, and the UI falls back to the category's icon for
   * one it does not recognise.
   */
  kind: string;
  category: HistoryCategory;
  headline: string;
  /** Second line: the provider, the reason, the error. */
  detail?: string | null;
  tint: HistoryTint;
  albumArtist?: string | null;
  album?: string | null;
  /** Set when the entry is about exactly one track, so the row links straight to it. */
  songId?: number | null;
  trackTitle?: string | null;
  trackCount: number;
  latestWrittenAtUtc: string;
  runId?: string | null;
  changes: HistoryRawChange[];
}

export interface HistoryFeedResponse {
  summaries: HistorySummary[];
  nextCursor?: string | null;
  /** Entries matching the current filters in the window — not field writes. */
  totalEventsInWindow: number;
  /** Entry count per category before the category filter — the chips' numbers. */
  categoryCounts: Partial<Record<HistoryCategory, number>>;
}

export async function fetchHistory(
  params: {
    from?: string;
    to?: string;
    artist?: string;
    album?: string;
    /** One or more categories; omitted means every category. */
    category?: HistoryCategory[];
    /** Narrow to warnings and failures — the "what broke" question, without picking categories. */
    problems?: boolean;
    cursor?: string;
    take?: number;
  } = {},
  signal?: AbortSignal
): Promise<HistoryFeedResponse> {
  const q = new URLSearchParams();
  if (params.from) q.set('from', params.from);
  if (params.to) q.set('to', params.to);
  if (params.artist) q.set('artist', params.artist);
  if (params.album) q.set('album', params.album);
  if (params.category?.length) q.set('category', params.category.join(','));
  if (params.problems) q.set('problems', 'true');
  if (params.cursor) q.set('cursor', params.cursor);
  if (params.take != null) q.set('take', String(params.take));
  const query = q.toString();
  return requestJson<HistoryFeedResponse>(`/api/history${query ? `?${query}` : ''}`, { signal });
}

// ── Artist discographies and following (Artists/, /api/artists/*) ────────────

/** A release kind, as the API names it. */
export type ArtistReleaseKind = 'album' | 'ep' | 'single' | 'compilation';

/**
 * How the server knows which catalog artist a library artist is. Only `linked` (the catalog lists
 * something you own), `chosen` (you picked it) and `followed` offer a discography; `unconfirmed`
 * comes with candidates to pick from.
 */
export type ArtistCatalogStatus = 'linked' | 'chosen' | 'followed' | 'unconfirmed' | 'not-found';

export interface ArtistCatalogInfo {
  status: ArtistCatalogStatus;
  deezerArtistId: string | null;
  name: string | null;
  pictureUrl: string | null;
  fans: number;
}

export interface CatalogArtist {
  id: string;
  name: string | null;
  pictureUrl: string | null;
  fans: number;
  albumCount: number;
}

export interface ArtistRelease {
  /** Kind plus normalized title: stable across editions. */
  key: string;
  kind: ArtistReleaseKind;
  title: string;
  releaseDate: string | null;
  coverUrl: string | null;
  explicit: boolean;
  /** Every catalog id of the release; "Get" sends them all and the server takes the biggest edition. */
  editionIds: string[];
  upcoming: boolean;
  ownedTracks: number;
  /** Known once the release has a canonical tracklist. */
  totalTracks: number | null;
  /** The album name as your songs are tagged, when you own some of it. */
  libraryAlbum: string | null;
  queuedTracks: number;
  downloadedTracks: number;
  failedTracks: number;
}

export interface FollowedArtist {
  id: number;
  deezerArtistId: string;
  name: string;
  pictureUrl: string | null;
  releaseKinds: ArtistReleaseKind[];
  autoDownload: boolean;
  followedAtUtc: string;
  lastCheckedAtUtc: string | null;
  nextCheckAtUtc: string | null;
  lastError: string | null;
  newReleaseCount: number;
}

export interface ArtistDiscography {
  artist: string;
  catalog: ArtistCatalogInfo;
  candidates: CatalogArtist[];
  follow: FollowedArtist | null;
  releases: ArtistRelease[];
  /** The catalog could not be read just now — not the same as an artist with no releases. */
  releasesUnavailable: boolean;
  downloadsEnabled: boolean;
  canChooseCatalogArtist?: boolean;
}

export async function fetchArtistDiscography(artist: string): Promise<ArtistDiscography> {
  return requestJson<ArtistDiscography>(
    `/api/artists/discography?artist=${encodeURIComponent(artist)}`
  );
}

/** Says which catalog artist a library artist is, when the name alone could not prove it. */
export async function chooseArtistCatalog(artist: string, deezerArtistId: string): Promise<void> {
  await requestJson('/api/artists/catalog-link', {
    method: 'POST',
    body: JSON.stringify({ artist, deezerArtistId })
  });
}

export interface AcquireReleaseResult {
  key: string | null;
  title: string | null;
  queued: number;
  requeued: number;
  alreadyOwned: number;
  alreadyQueued: number;
  capped: number;
  error: string | null;
}

export interface AcquireReleasesResult {
  queued: number;
  capped: number;
  /** Releases not looked at because the request's track limit was already spent. */
  skippedReleases: number;
  jobStarted: boolean;
  results: AcquireReleaseResult[];
}

/** "Get album" / "Get discography": queues the missing tracks of the given releases. */
export async function acquireArtistReleases(
  artist: string,
  releases: Pick<ArtistRelease, 'key' | 'editionIds' | 'kind'>[]
): Promise<AcquireReleasesResult> {
  return requestJson<AcquireReleasesResult>('/api/artists/acquire', {
    method: 'POST',
    body: JSON.stringify({ artist, releases })
  });
}

export async function searchCatalogArtists(
  q: string,
  signal?: AbortSignal
): Promise<CatalogArtist[]> {
  const result = await requestJson<{ artists: CatalogArtist[] }>(
    `/api/artists/search?q=${encodeURIComponent(q)}`,
    { signal }
  );
  return result.artists;
}

/** What the monitor decided about a release of a followed artist. */
export type FollowedReleaseDecision =
  | 'queued'
  | 'owned'
  | 'noticed'
  | 'skipped-old'
  | 'failed'
  | 'baseline';

export interface FollowedRelease {
  id: number;
  followId: number;
  artist: string;
  title: string;
  kind: ArtistReleaseKind;
  releaseDate: string | null;
  coverUrl: string | null;
  decision: FollowedReleaseDecision;
  tracksQueued: number;
  decidedAtUtc: string;
}

export interface FollowingResponse {
  follows: FollowedArtist[];
  recent: FollowedRelease[];
  monitorEnabled: boolean;
  downloadsEnabled: boolean;
}

export async function fetchFollowing(): Promise<FollowingResponse> {
  return requestJson<FollowingResponse>('/api/artists/following');
}

export async function followArtist(input: {
  deezerArtistId: string;
  /** The library's name for the artist, so its page finds the follow under its own spelling. */
  artist?: string;
  releaseKinds?: ArtistReleaseKind[];
  autoDownload?: boolean;
}): Promise<FollowedArtist> {
  return requestJson<FollowedArtist>('/api/artists/following', {
    method: 'POST',
    body: JSON.stringify(input)
  });
}

export async function updateFollow(
  id: number,
  input: { releaseKinds?: ArtistReleaseKind[]; autoDownload?: boolean }
): Promise<FollowedArtist> {
  return requestJson<FollowedArtist>(`/api/artists/following/${id}`, {
    method: 'PATCH',
    body: JSON.stringify(input)
  });
}

export async function unfollowArtist(id: number): Promise<void> {
  return requestVoid(`/api/artists/following/${id}`, { method: 'DELETE' });
}

export interface ArtistMonitorResult {
  artistsChecked: number;
  newReleases: number;
  tracksQueued: number;
  idleReason: string | null;
}

export async function checkFollowedArtist(id: number): Promise<ArtistMonitorResult> {
  return requestJson<ArtistMonitorResult>(`/api/artists/following/${id}/check`, { method: 'POST' });
}

/** An artist the caller has been listening to lately and does not follow yet. */
export interface ArtistSuggestion {
  artist: string;
  /** Plays in the last 90 days, and how many different songs they were of. */
  plays: number;
  songs: number;
  lastPlayedAtUtc: string;
  /** Present only when the catalog artist is already proven; otherwise follow from the artist page. */
  deezerArtistId?: string;
}

export async function fetchArtistSuggestions(): Promise<ArtistSuggestion[]> {
  const result = await requestJson<{ suggestions: ArtistSuggestion[] }>('/api/artists/suggestions');
  return result.suggestions;
}

export type ListeningRange = '4w' | '6m' | '1y' | 'all';

export interface ListeningTotals {
  streams: number;
  minutes: number;
  distinctTracks: number;
  distinctArtists: number;
  distinctAlbums: number;
}

export interface ListeningTopTrack {
  songId: number;
  title: string;
  artist?: string;
  album?: string;
  streams: number;
  minutes: number;
}

export interface ListeningTopArtist {
  name: string;
  streams: number;
  minutes: number;
  songId: number;
}

export interface ListeningTopAlbum {
  album: string;
  albumArtist?: string;
  streams: number;
  minutes: number;
  songId: number;
}

export interface ListeningTopGenre {
  name: string;
  streams: number;
}

export interface ListeningDay {
  date: string;
  streams: number;
  minutes: number;
}

export interface ListeningFacts {
  longestStreak?: { days: number; start: string; end: string };
  currentStreakDays: number;
  busiestDay?: { date: string; streams: number };
  mostRepeated?: { songId: number; title: string; artist?: string; date: string; streams: number };
  nightOwlShare?: number;
  peakHour?: number;
}

export interface ListeningRecentStream {
  songId: number;
  title: string;
  artist?: string;
  album?: string;
  playedAtUtc: string;
}

export interface ListeningSkippedTrack {
  songId: number;
  title: string;
  artist?: string;
  album?: string;
  skips: number;
  /** Plays of the song in the same range: a skipped song still counted as a play. */
  plays: number;
  /** Where in the song Next was usually pressed; absent when no skip carried a position. */
  medianPositionSeconds?: number | null;
}

export interface ListeningSkippedArtist {
  name: string;
  skips: number;
  plays: number;
}

/** Next presses in the range: only the ones a person made, never a song ending. */
export interface ListeningSkips {
  total: number;
  topTracks: ListeningSkippedTrack[];
  topArtists: ListeningSkippedArtist[];
}

export interface ListeningStats {
  range: ListeningRange;
  fromUtc?: string;
  trackingSinceUtc?: string;
  totals: ListeningTotals;
  topTracks: ListeningTopTrack[];
  topArtists: ListeningTopArtist[];
  topAlbums: ListeningTopAlbum[];
  topGenres: ListeningTopGenre[];
  /** Streams per local hour, 24 entries. */
  clock: number[];
  /** Streams per weekday, Monday first. */
  weekdays: number[];
  days: ListeningDay[];
  facts: ListeningFacts;
  recent: ListeningRecentStream[];
  skips?: ListeningSkips;
}

export type ListeningSkipSource = 'app' | 'system' | 'widget' | 'assistant';

/** One Next a person pressed. `id` is made on the device, so sending one twice counts it once. */
export interface ListeningSkip {
  id: string;
  songId: number;
  skippedAtUtc: string;
  positionSeconds: number | null;
  source: ListeningSkipSource;
}

export async function postListeningSkips(skips: readonly ListeningSkip[]): Promise<void> {
  await requestJson<{ recorded: number }>('/api/listening/skips', {
    method: 'POST',
    body: JSON.stringify({ skips }),
    keepalive: true
  });
}

/** The caller's own listening stats; the offset puts the clock and the day buckets in local time. */
export async function fetchListeningStats(
  range: ListeningRange,
  utcOffsetMinutes: number = -new Date().getTimezoneOffset()
): Promise<ListeningStats> {
  return requestJson<ListeningStats>(
    `/api/listening/stats?range=${range}&utcOffsetMinutes=${utcOffsetMinutes}`
  );
}

// ── Instance settings (admin) ───────────────────────────────────────────────
// Mirrors InstanceSettingsEndpoints.cs. Keys, models, URLs and integrations an admin can set in
// the app instead of the environment. A secret's value never comes back, only whether one is set.

export type InstanceSettingGroup =
  | 'acoustid'
  | 'email'
  | 'ai-grading'
  | 'lyrics'
  | 'navidrome'
  | 'lastfm';
export type InstanceSettingKind = 'text' | 'url' | 'email' | 'secret';
/** `environment` wins and locks the field; `default` is the options class's own value. */
export type InstanceSettingSource = 'environment' | 'saved' | 'default';

export interface InstanceSettingPin {
  /** What a compose deployment sets, e.g. `NAVIDROME_URL`. */
  variable: string;
  /** The same setting for any other deployment, e.g. `Navidrome__BaseUrl`. */
  configVariable: string;
}

export interface InstanceSettingView {
  /** The configuration path, e.g. `QualityGrading:Model`. */
  key: string;
  group: InstanceSettingGroup;
  kind: InstanceSettingKind;
  source: InstanceSettingSource;
  hasValue: boolean;
  /** A usable saved value exists, even while the environment hides it. */
  hasSavedValue: boolean;
  /** The effective value; always null for a secret. */
  value: string | null;
  /** Null for a secret. */
  defaultValue: string | null;
  /** Only when `source` is `environment`: the variable that fixes this field. */
  pinnedBy: InstanceSettingPin | null;
}

/** Saved values the server is ignoring (quarantined at startup). Never holds a value. */
export interface InstanceSettingsProblem {
  keys: string[];
  reason: string;
}

export interface InstanceSettings {
  settings: InstanceSettingView[];
  problems: InstanceSettingsProblem[];
}

/** `key` is null for an error about a combination of settings. */
export interface InstanceSettingError {
  key: string | null;
  message: string;
}

export type InstanceSettingsSaveResult =
  | { ok: true; settings: InstanceSettings }
  | { ok: false; message: string; errors: InstanceSettingError[] };

export async function fetchInstanceSettings(): Promise<InstanceSettings> {
  return requestJson<InstanceSettings>('/api/settings/instance');
}

/**
 * Applied all together or not at all. An absent key is untouched, null clears it, text sets it.
 * A 400 is a refusal to show beside the fields, not an exception.
 */
export async function saveInstanceSettings(
  values: Record<string, string | null>
): Promise<InstanceSettingsSaveResult> {
  const path = '/api/settings/instance';
  const response = await fetch(`${API_PREFIX}${path}`, {
    method: 'PUT',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ values }),
    cache: 'no-store'
  });
  if (response.status === 400) {
    const body = (await response.json().catch(() => null)) as {
      message?: string;
      errors?: InstanceSettingError[];
    } | null;
    if (body && Array.isArray(body.errors)) {
      return { ok: false, message: body.message ?? 'Not saved.', errors: body.errors };
    }
    throw new ApiError(body?.message ?? 'Not saved.', null, 400);
  }
  await throwIfFailed(path, response);
  return { ok: true, settings: (await response.json()) as InstanceSettings };
}

// ── Per-user scrobbling (Last.fm & ListenBrainz) ────────────────────────────

export interface ScrobbleQueueSummary {
  pendingCount: number;
  failedCount: number;
  lastScrobbledAtUtc: string | null;
  lastError: string | null;
}

export interface ScrobblingStatusResponse {
  lastFmAppConfigured: boolean;
  lastFmConnected: boolean;
  lastFmUsername: string | null;
  listenBrainzConnected: boolean;
  listenBrainzBaseUrl: string;
  listenBrainzUsername: string | null;
  sendNowPlaying: boolean;
  queue: ScrobbleQueueSummary;
}

export interface ScrobbleConnectionTestResponse {
  ok: boolean;
  username: string | null;
  error: string | null;
}

export async function fetchScrobblingStatus(): Promise<ScrobblingStatusResponse> {
  return requestJson<ScrobblingStatusResponse>('/api/scrobbling/status');
}

export async function updateScrobblingPreferences(
  sendNowPlaying: boolean
): Promise<ScrobblingStatusResponse> {
  return requestJson<ScrobblingStatusResponse>('/api/scrobbling/preferences', {
    method: 'PATCH',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ sendNowPlaying })
  });
}

export async function startLastFmConnect(): Promise<{ authorizationUrl: string }> {
  return requestJson<{ authorizationUrl: string }>('/api/scrobbling/lastfm/connect');
}

export async function testLastFmConnection(): Promise<ScrobbleConnectionTestResponse> {
  return requestJson<ScrobbleConnectionTestResponse>('/api/scrobbling/lastfm/test', {
    method: 'POST'
  });
}

export async function disconnectLastFm(): Promise<ScrobblingStatusResponse> {
  return requestJson<ScrobblingStatusResponse>('/api/scrobbling/lastfm', {
    method: 'DELETE'
  });
}

export async function saveListenBrainzSettings(payload: {
  baseUrl?: string | null;
  token?: string | null;
}): Promise<ScrobblingStatusResponse> {
  return requestJson<ScrobblingStatusResponse>('/api/scrobbling/listenbrainz', {
    method: 'PUT',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(payload)
  });
}

export async function testListenBrainzConnection(payload?: {
  baseUrl?: string | null;
  token?: string | null;
}): Promise<ScrobbleConnectionTestResponse> {
  return requestJson<ScrobbleConnectionTestResponse>('/api/scrobbling/listenbrainz/test', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(payload ?? {})
  });
}

export async function disconnectListenBrainz(): Promise<ScrobblingStatusResponse> {
  return requestJson<ScrobblingStatusResponse>('/api/scrobbling/listenbrainz', {
    method: 'DELETE'
  });
}

export async function retryFailedScrobbles(): Promise<ScrobblingStatusResponse> {
  return requestJson<ScrobblingStatusResponse>('/api/scrobbling/queue/retry', {
    method: 'POST'
  });
}

export async function clearFailedScrobbles(): Promise<ScrobblingStatusResponse> {
  return requestJson<ScrobblingStatusResponse>('/api/scrobbling/queue/failed', {
    method: 'DELETE'
  });
}

export async function reportScrobbleNowPlaying(songId: number): Promise<void> {
  await requestJson<unknown>('/api/scrobbling/now-playing', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ songId })
  });
}

export async function submitScrobble(
  songId: number,
  playedAtUtc: string,
  listenedSeconds: number
): Promise<void> {
  await requestJson<unknown>('/api/scrobbling/scrobble', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ songId, playedAtUtc, listenedSeconds })
  });
}
