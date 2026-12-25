import { ApiError, requestJson, requestJsonIfChanged, type Revalidated } from '#lib/api/core.ts';
import { LIBRARY_ALBUMS_PATH, LIBRARY_SONGS_PATH } from '#lib/library-requests.ts';
import {
  coverUrlForSong,
  coverVersionOf,
  getCoverVersion,
  getSongCoverUrl,
  resetCoverVersions,
  setCoverVersions
} from '#lib/media-urls.ts';
import type { LyricsProvenance, LyricsSyncStatus } from '#lib/types.ts';

export interface ApiSong {
  id: number;
  sourcePath: string;
  destinationPath?: string | null;
  /**
   * Set only on rows shared with you; absent means you own this song. Resolve the display name
   * with `songsStore.grantorOf` — an id on its own is not a label.
   */
  sharedByUserId?: string | null;
  /**
   * Server-computed "playable from the built library" — sent for every row. Shared rows have always
   * carried it, because they publish no `destinationPath` for a client to infer it from; own rows
   * gained it so the definition lives in one place rather than one per client. `isBuiltSong` still
   * falls back to deriving it, for a server older than the field.
   */
  isBuilt?: boolean;
  fileName: string;
  extension?: string | null;
  fileSizeBytes: number;
  artist?: string | null;
  /** Discrete credited artist names, ';'-joined (e.g. "21 Savage; Travis Scott; Metro Boomin"). */
  artists?: string | null;
  albumArtist?: string | null;
  album?: string | null;
  title?: string | null;
  year?: number | null;
  trackNumber?: number | null;
  discNumber?: number | null;
  durationSeconds?: number | null;
  /**
   * Whether the file has been fingerprinted. The list does not carry the Chromaprint string itself
   * (kilobytes per song); a track's own is `EnrichmentDetail.fingerprint`.
   */
  hasFingerprint?: boolean;
  isrc?: string | null;
  musicBrainzId?: string | null;
  musicBrainzReleaseId?: string | null;
  spotifyId?: string | null;
  acoustIdTrackId?: string | null;
  lrclibId?: string | null;
  /** Genres, ';'-joined multi-value (e.g. "Hip Hop; Rap"). */
  genre?: string | null;
  /** Full release date as an ISO string (YYYY-MM-DD or partial); {@link year} is the coarse form. */
  releaseDate?: string | null;
  /** Original (first) release date of the release-group, ISO string. */
  label?: string | null;
  enrichmentStatus?: string | number | null;
  /** Set on a soft-deleted row, which the list only carries when asked to include them. */
  deletedAtUtc?: string | null;
  /**
   * When the track entered the collection — stamped once at first index and never rewritten. This is
   * the field "recently added" sorts on: the index time moves whenever the file changes on disk and
   * the build time is cleared by any rebuild, so both drag long-owned tracks back to the top. For a
   * row from before the column existed the server sends the older of those two instead.
   */
  acquiredAtUtc?: string | null;
  /** Pipeline build state: Pending/Copied/Tagged/Done/Failed (number or string). */
  libraryBuildStatus?: string | number | null;
  matchedBy?: string | null;
  matchConfidence?: number | null;
  matchWarnings?: string[] | null;
  /**
   * Whether this is a commercially released recording or unreleased material (leak, snippet, stem,
   * session). Derived server-side by `ReleaseClassifier` — chiefly from the community-tracker
   * category the enrichment match recorded. "Unknown" when nothing in the row says either way.
   */
  releaseClassification?: ReleaseClassification | null;
  originalMetadataCaptured?: boolean | null;
  lyricsStatus?: string | null;
  hasSyncedLyrics?: boolean | null;
  hasPlainLyrics?: boolean | null;
  isInstrumental?: boolean | null;
  syncedLyrics?: string | null;
  plainLyrics?: string | null;
  /** True when an AI transcription exists. The (large) text is fetched on demand via fetchTrackLyrics. */
  hasTranscribedLyrics?: boolean | null;
  /** Which lyrics the synced viewer shows when both exist: "Lrclib" | "Transcribed". */
  preferredLyricsSource?: string | null;
  /** How much of this song's displayed lyrics came from an AI. */
  lyricsProvenance?: LyricsProvenance | null;
  /** What the timing check concluded about the stored LRC. */
  lyricsSyncStatus?: LyricsSyncStatus | null;
  lyricsSyncOffsetMs?: number | null;
  /** Sample rate in Hz (e.g. 44100). Shown in track details when present. */
  sampleRate?: number | null;
  /** Bitrate in kbps (e.g. 320, 1411). Shown in track details when present. */
  bitRate?: number | null;
  /** ReplayGain 2.0 / Opus R128 track loudness adjustment in dB (-18 LUFS reference). */
  replayGainTrackGain?: number | null;
  /** ReplayGain track sample peak (linear amplitude). */
  replayGainTrackPeak?: number | null;
  /** ReplayGain 2.0 / Opus R128 album loudness adjustment in dB (-18 LUFS reference). */
  replayGainAlbumGain?: number | null;
  /** ReplayGain album sample peak (linear amplitude). */
  replayGainAlbumPeak?: number | null;
  /** Optional explicit album cover URL (e.g. Spotify CDN links on Spotify pages). For
   * library tracks the backend leaves this unset and signals art via {@link hasCoverArt}. */
  albumArt?: string | null;
  /** True when the track has resolvable artwork (embedded, or a cover/folder/front.* image in
   * its directory). The image bytes are fetched lazily from {@link getSongCoverUrl}. */
  hasCoverArt?: boolean | null;
  /** Content version of the track's cover (only when {@link hasCoverArt}): append as `v` on the
   * cover URL so the response can be cached immutably. Changes whenever the cover can change. */
  coverVersion?: string | null;
  /** When the user liked this song; null/undefined = not liked. Also the "recently liked" sort key. */
  likedAtUtc?: string | null;
  /** Times playback of this track was started (client-reported). */
  playCount?: number | null;
  lastPlayedAtUtc?: string | null;
  /** How the file got here: already in the source library, downloaded by MusicHoarder, or instance-synced. */
  originKind?: SongOriginKind | null;
  /** Which collection asked for it — the wishlist link behind a download. */
  originSource?: SongOriginSource | null;
  /** Names the specific collection ("Liked Songs", a playlist name, a URL host) when there is one. */
  originDetail?: string | null;
  /**
   * When the track was saved on Spotify — Spotify's own timestamp, NOT {@link likedAtUtc} (the local
   * heart). Covers any Spotify collection: a playlist you collect contributes the date the track
   * entered *that playlist*, so this answers "Spotify knows about this, and when", not "I saved it".
   * For the latter use {@link spotifyLikedAtUtc}.
   */
  spotifyAddedAtUtc?: string | null;
  /**
   * When you saved this track to your Spotify Liked Songs. Narrower than {@link spotifyAddedAtUtc}:
   * a playlist add never sets it, so this is the one the "Spotify Liked" filter can trust.
   */
  spotifyLikedAtUtc?: string | null;
  /** True when a music video for this track is on disk and playable. */
  hasMusicVideo?: boolean | null;
  /**
   * Whether you asked for this track or album completion added it because you already owned another
   * track from the same album. A stored column, unlike the derived `origin*` fields above.
   *
   * Prefer {@link isAlbumFill}: this one is the enum's name.
   */
  acquisitionIntent?: SongAcquisitionIntent | null;
  /**
   * Server-decided "album completion added this". The same fact as `acquisitionIntent === 'AlbumFill'`
   * with the string comparison done once, on the side that owns the enum. Absent on rows shared with
   * you, since that projection carries no intent.
   */
  isAlbumFill?: boolean | null;
}

/**
 * "Unreleased" = a community tracker says so. "LikelyUnreleased" = every provider ran and none
 * found anything, which is good circumstantial evidence but also catches badly-tagged files and
 * genuinely obscure releases. "Unknown" = no evidence either way.
 */
export type ReleaseClassification = 'Unknown' | 'Released' | 'Unreleased' | 'LikelyUnreleased';

export type SongOriginKind = 'Scanned' | 'Downloaded' | 'Synced';
export type SongOriginSource =
  | 'None'
  | 'SpotifyLiked'
  | 'SpotifyPlaylist'
  | 'DeezerPlaylist'
  | 'YouTubePlaylist'
  | 'DirectUrl'
  | 'AlbumCompletion'
  | 'ArtistRequest'
  | 'FollowedArtist';

export type SongAcquisitionIntent = 'Explicit' | 'AlbumFill';

/**
 * True when this track is in your Spotify Liked Songs.
 *
 * Reads {@link ApiSong.spotifyLikedAtUtc} rather than `originSource`, because the two answer
 * different questions: `originSource` names the wishlist collection that *fetched* the file, so it
 * misses every track you already owned when you liked it, and a track in both a playlist and your
 * likes reports the playlist. The date comes from the liked-songs match sweep, which sees all of them.
 */
export function isSpotifyLiked(s: ApiSong): boolean {
  return Boolean(s.spotifyLikedAtUtc);
}

/**
 * True when a scan found this file already sitting in your source library, as opposed to
 * MusicHoarder fetching it. Derived server-side from the file's root, so it follows the file: a
 * quality upgrade that rewrites the path into the download root moves a track out of this set.
 */
export function isLocalFile(s: ApiSong): boolean {
  return s.originKind === 'Scanned';
}

/** True when you imported this track yourself from a URL (the Add-from-URL dialog). */
export function isAddedByLink(s: ApiSong): boolean {
  return s.originSource === 'DirectUrl';
}

/** True when a music video for this track is downloaded and playable. */
export function hasMusicVideo(s: ApiSong): boolean {
  return Boolean(s.hasMusicVideo);
}

/**
 * Epoch ms of the Spotify save date, 0 when unknown (sorts such rows last).
 *
 * Prefers the Liked Songs date: for a track that is both liked and in a collected playlist, the
 * moment you saved it is the more meaningful one, and `spotifyAddedAtUtc` may hold the playlist's
 * add date instead.
 */
export function spotifyAddedTime(s: ApiSong): number {
  const iso = s.spotifyLikedAtUtc ?? s.spotifyAddedAtUtc;
  const ms = iso ? Date.parse(iso) : NaN;
  return Number.isNaN(ms) ? 0 : ms;
}

/** The earliest parseable stamp of the candidates, or null when none parse. */
function oldestIso(candidates: (string | null | undefined)[]): string | null {
  let oldest: string | null = null;
  let oldestMs = Number.POSITIVE_INFINITY;
  for (const candidate of candidates) {
    if (!candidate) continue;
    const ms = Date.parse(candidate);
    if (Number.isNaN(ms) || ms >= oldestMs) continue;
    oldest = candidate;
    oldestMs = ms;
  }
  return oldest;
}

/**
 * Epoch ms of when this song was liked, 0 when it isn't liked at all.
 *
 * `likedAtUtc` records when *this app* learned about the like, not when you made it: the Spotify
 * auto-like sweep stamps every song it matches in one pass with a single `now`, so thousands of
 * rows tie on one instant and "newest liked first" degenerates into the list's tie-break order. An
 * earlier `spotifyAddedAtUtc` is the real like moment, so it wins — same rule as
 * {@link songAddedIso}, and hearts you clicked here (no Spotify save, or a later one) are untouched.
 */
export function songLikedTime(
  s: ApiSong,
  likedAtOf: (song: ApiSong) => string | null | undefined = (song) => song.likedAtUtc
): number {
  const likedAt = likedAtOf(s);
  if (!likedAt) return 0;
  // The Liked Songs date first: a collected playlist's add date is not a like moment, so it must not
  // be allowed to pull a song's "when did I like this" earlier than it really was.
  const iso = oldestIso([s.spotifyLikedAtUtc ?? s.spotifyAddedAtUtc, likedAt]);
  const ms = iso ? Date.parse(iso) : NaN;
  return Number.isNaN(ms) ? 0 : ms;
}

export interface SongsResponse {
  count: number;
  includeDeleted: boolean;
  songs: ApiSong[];
  /** One entry per account whose music appears in `songs`. Empty when nothing was shared with you. */
  grantors?: Grantor[];
  /**
   * Only on a status-filtered request (Tag review's queue): the file's own tags for each row whose
   * enrichment changed them, keyed by song id. The library list does not carry them.
   */
  originalTags?: Record<string, OriginalTags>;
}

/** A file's tags from before enrichment changed them. */
export interface OriginalTags {
  title?: string | null;
  artist?: string | null;
  album?: string | null;
}

/**
 * A row of Tag review's queue: a library row plus the file's own tags, which the queue titles a row
 * with before its detail has loaded.
 */
export type ReviewQueueSong = ApiSong & {
  originalTitle?: string | null;
  originalArtist?: string | null;
  originalAlbum?: string | null;
};

/** An account whose music appears in your library, for the "Shared by …" attribution. */
export interface Grantor {
  userId: string;
  /** Null when they never set a name — the UI picks neutral wording. Never their email. */
  displayName: string | null;
  songCount: number;
}

/**
 * Who shared what, from the most recent `fetchSongsIfChanged()`.
 *
 * Module state, mirroring the other client singletons that survive client-side navigation. It is
 * refreshed on every songs fetch and cleared on sign-out, so it cannot outlive the session that
 * produced it.
 *
 * NOT REACTIVE, and it cannot be: this is a plain `.ts` module, so `$state` is unavailable here.
 * UI must read `songsStore.grantors` / `songsStore.grantorOf`, which mirror this into a rune when
 * a fetch resolves. A `$derived` over this variable would compute once before the first fetch
 * lands and then stay clean forever, so the "shared by X" label would never appear.
 */
let grantors: Grantor[] = [];

/** Every account currently sharing music with you, in server order. Prefer `songsStore.grantors`. */
export function currentGrantors(): Grantor[] {
  return grantors;
}

/** Clear the grantor lookup. Called from sign-out alongside the other client-side resets. */
export function resetGrantors(): void {
  grantors = [];
}

export type NormalizedEnrichmentStatus =
  | 'pending'
  | 'processing'
  | 'complete'
  | 'failed'
  | 'needsreview';

/** True for a song of your own whose match is uncertain: it plays, and waits in Tag review. */
export function awaitsReview(song: Pick<ApiSong, 'enrichmentStatus' | 'sharedByUserId'>): boolean {
  return !song.sharedByUserId && mapEnrichmentStatus(song.enrichmentStatus) === 'needsreview';
}

export function mapEnrichmentStatus(status?: string | number | null): NormalizedEnrichmentStatus {
  if (typeof status === 'number') {
    switch (status) {
      case 1:
        return 'complete';
      case 2:
        return 'needsreview';
      case 3:
        return 'failed';
      default:
        return 'pending';
    }
  }

  if (typeof status === 'string') {
    const normalized = status.toLowerCase();
    if (normalized === 'failed') return 'failed';
    if (normalized === 'matched' || normalized === 'complete') return 'complete';
    if (normalized === 'needsreview') return 'needsreview';
    if (normalized === 'running' || normalized === 'processing') {
      return 'processing';
    }
  }

  return 'pending';
}

const ENRICHMENT_STATUS_LABELS: Record<NormalizedEnrichmentStatus, string> = {
  pending: 'Pending',
  processing: 'Processing',
  complete: 'Matched',
  needsreview: 'Needs review',
  failed: 'Failed'
};

/** Plain-language label for an enrichment status value (e.g. "NeedsReview" → "Needs review"). */
export function formatEnrichmentStatusLabel(status?: string | number | null): string {
  if (status == null || status === '') return '—';
  return ENRICHMENT_STATUS_LABELS[mapEnrichmentStatus(status)];
}

// ── Album grouping ────────────────────────────────────────────────────────────

const UNKNOWN_ALBUM = 'Unknown Album';
const UNKNOWN_ARTIST = 'Unknown Artist';

/**
 * One album card exactly as `GET /api/albums` groups it.
 *
 * The grouping rules live on the server now. They used to live here, in full, and in a second full
 * copy in the retired native Android client — which is how the same album added-date rule came to need fixing twice
 * and two separate `each_key_duplicate` crashes came to ship. Anything below this line that looks
 * like a grouping decision is a bug: the client's remaining job is to join the track ids against the
 * songs it already holds.
 */
export interface AlbumSummaryDto {
  /**
   * Stable key, and the `?album=` URL parameter. For built songs this is the destination folder
   * directory — the same unit Navidrome groups on — so one album name split across releases shows as
   * the separate cards the player shows. Unbuilt songs fall back to {@link nameKey}.
   */
  key: string;
  /**
   * Every destination folder this card covers — `[key]` for a plain card, and all of the merged
   * folders (representative first) for a merged one. Lets callers resolve an `?album=<folder>`
   * deep-link pointing at a folder that lost the representative election, and tells AlbumPage
   * whether it may pass a single-folder hint to the backend.
   */
  folderKeys: string[];
  /** `artistLower::titleLower` — the name-level identity, and the legacy deep-link shape. */
  nameKey: string;
  title: string;
  artist: string;
  /** The earliest year the tracks agree on — a deluxe reissue's tracks carry the reissue year. */
  year: number | null;
  trackCount: number;
  durationSeconds: number;
  byteSize: number;
  genre: string | null;
  label: string | null;
  catalogNumber: string | null;
  upc: string | null;
  releaseDate: string | null;
  musicBrainzReleaseId: string | null;
  /** The first track with artwork; {@link AlbumSummary.coverUrl} is the resolved URL. */
  coverSongId: number | null;
  /**
   * Most recent added-date over the tracks that are yours rather than album fill, falling back to
   * all of them for an album that is nothing but fill. What "Recently added" sorts on.
   */
  addedAtUtc: string | null;
  playCount: number;
  /** The album's tracks, ordered by track number then title. Join against the songs list. */
  trackIds: number[];
}

/** An {@link AlbumSummaryDto} joined against the songs the client holds — see {@link hydrateAlbums}. */
export interface AlbumSummary extends AlbumSummaryDto {
  coverUrl: string | null;
  /** The album's songs in {@link AlbumSummaryDto.trackIds} order. */
  songs: ApiSong[];
}

/** Audio format filter values supported by `/api/albums`, `/api/genres`, `/api/decades`, and URL params. */
export type AudioFormatFilter = 'lossless' | 'lossy';

const LOSSLESS_EXTENSIONS = new Set(['flac', 'alac', 'wav', 'aiff', 'aif', 'ape', 'wv']);

function normalizedExtension(song: Pick<ApiSong, 'extension'>): string {
  const raw = (song.extension ?? '').trim().toLowerCase();
  return raw.startsWith('.') ? raw.slice(1) : raw;
}

/** True when the track's file extension is a lossless codec (mirrors backend `LibraryAttributes.IsLossless`). */
export function isLosslessSong(song: Pick<ApiSong, 'extension'>): boolean {
  const ext = normalizedExtension(song);
  return ext.length > 0 && LOSSLESS_EXTENSIONS.has(ext);
}

/** True when the track has a non-empty lossy file extension (mirrors backend `LibraryAttributes.IsLossy`). */
export function isLossySong(song: Pick<ApiSong, 'extension'>): boolean {
  const ext = normalizedExtension(song);
  return ext.length > 0 && !LOSSLESS_EXTENSIONS.has(ext);
}

/**
 * Splits a track's ';'-joined genre tag into distinct, trimmed, case-folded genres, preserving
 * first-seen display casing (mirrors backend `LibraryAttributes.SplitGenres`).
 */
export function genresForSong(song: Pick<ApiSong, 'genre'>): string[] {
  const raw = song.genre;
  if (!raw) return [];
  const seen = new Set<string>();
  const genres: string[] = [];
  for (const part of raw.split(';')) {
    const trimmed = part.trim();
    if (!trimmed) continue;
    const folded = trimmed.toLowerCase();
    if (seen.has(folded)) continue;
    seen.add(folded);
    genres.push(trimmed);
  }
  return genres;
}

/** Maps a track year to its release decade key (`"1990s"`) or `"unknown"` when missing/non-positive. */
export function decadeKeyForYear(year: number | null | undefined): string {
  if (typeof year !== 'number' || !Number.isFinite(year) || year <= 0) {
    return 'unknown';
  }
  return `${Math.floor(year / 10) * 10}s`;
}

/** Which albums to ask for. Every field narrows the SONGS before they are grouped. */
export interface AlbumQuery {
  /** Only songs that reached the destination library. Default true — what the grid shows. */
  builtOnly?: boolean;
  /** Fold cards that are the same album under different destination folders. Default true. */
  merge?: boolean;
  artist?: string | null;
  /** A year, or `"unknown"` for the no-year bucket. */
  year?: string | null;
  unreleased?: boolean;
  /** Genre name matched case-insensitively across ';'-joined values. */
  genre?: string | null;
  /** Release decade (`"1990s"`, `"1990"`, or `"unknown"`). */
  decade?: string | null;
  /** Audio format (`"lossless"` or `"lossy"`). */
  format?: AudioFormatFilter | null;
}

function albumsPath(query: AlbumQuery): string {
  const params = new URLSearchParams();
  if (query.builtOnly === false) params.set('builtOnly', 'false');
  if (query.merge === false) params.set('merge', 'false');
  if (query.artist) params.set('artist', query.artist);
  if (query.year) params.set('year', query.year);
  if (query.unreleased) params.set('unreleased', 'true');
  if (query.genre) params.set('genre', query.genre);
  if (query.decade) params.set('decade', query.decade);
  if (query.format) params.set('format', query.format);
  return `${LIBRARY_ALBUMS_PATH}${params.size > 0 ? `?${params}` : ''}`;
}

export interface GenreIndexItem {
  key: string;
  label: string;
  albumCount: number;
  trackCount: number;
  byteSize: number;
  durationSeconds: number;
  coverSongId: number | null;
  coverArtist: string;
  coverTitle: string;
}

export interface DecadeIndexItem {
  key: string;
  label: string;
  startYear: number | null;
  albumCount: number;
  trackCount: number;
  byteSize: number;
  durationSeconds: number;
  coverSongId: number | null;
  coverArtist: string;
  coverTitle: string;
}

export async function fetchGenres(opts?: {
  builtOnly?: boolean;
  format?: AudioFormatFilter | null;
}): Promise<GenreIndexItem[]> {
  const params = new URLSearchParams();
  if (opts?.builtOnly === false) params.set('builtOnly', 'false');
  if (opts?.format) params.set('format', opts.format);
  const path = `/api/genres${params.size > 0 ? `?${params}` : ''}`;
  const result = await requestJson<{ genres: GenreIndexItem[] }>(path);
  return result.genres ?? [];
}

export async function fetchDecades(opts?: {
  builtOnly?: boolean;
  format?: AudioFormatFilter | null;
}): Promise<DecadeIndexItem[]> {
  const params = new URLSearchParams();
  if (opts?.builtOnly === false) params.set('builtOnly', 'false');
  if (opts?.format) params.set('format', opts.format);
  const path = `/api/decades${params.size > 0 ? `?${params}` : ''}`;
  const result = await requestJson<{ decades: DecadeIndexItem[] }>(path);
  return result.decades ?? [];
}

export async function fetchAlbums(query: AlbumQuery = {}): Promise<AlbumSummaryDto[]> {
  const result = await requestJson<{ albums: AlbumSummaryDto[] }>(albumsPath(query));
  return result.albums ?? [];
}

/**
 * {@link fetchAlbums} for a caller that already holds the cards: `etag` is the validator they came
 * with, and must have come from the same `query`. See {@link requestJsonIfChanged}.
 */
export async function fetchAlbumsIfChanged(
  query: AlbumQuery,
  etag: string | null
): Promise<Revalidated<AlbumSummaryDto[]>> {
  const result = await requestJsonIfChanged<{ albums: AlbumSummaryDto[] }>(albumsPath(query), etag);
  return result.notModified ? result : { ...result, data: result.data.albums ?? [] };
}

/**
 * Join album cards against the songs already in memory.
 *
 * The songs must be the very objects the songs store holds, not copies: the store mutates a row in
 * place when you tap a heart or play a track, and the album views only see that because they hold
 * the same object. Copying here would make a heart tap look like nothing happened.
 */
export function hydrateAlbums(
  albums: AlbumSummaryDto[],
  songsById: Map<number, ApiSong>
): AlbumSummary[] {
  return albums.map((album) => ({
    ...album,
    coverUrl:
      album.coverSongId != null
        ? getSongCoverUrl(
            album.coverSongId,
            undefined,
            songsById.get(album.coverSongId)?.coverVersion
          )
        : null,
    // A song can be missing when the two fetches straddle a library change; dropping it is the
    // honest answer, and the next refresh reconciles.
    songs: album.trackIds
      .map((id) => songsById.get(id))
      .filter((song): song is ApiSong => song !== undefined)
  }));
}

function nonEmpty(value: string | null | undefined): string | null {
  const trimmed = (value ?? '').trim();
  return trimmed.length > 0 ? trimmed : null;
}

/**
 * When a song entered the collection, as an ISO string — {@link ApiSong.acquiredAtUtc}, which the
 * server already falls back for on a row predating that column (to the older of its index and build
 * stamps, the same rule `GET /api/albums` applies).
 *
 * An EARLIER {@link ApiSong.spotifyAddedAtUtc} wins over all of them. `acquiredAtUtc` is the moment
 * the file landed, which for a wishlist download is when the downloader got round to it — so a
 * years-old Spotify save drips in with a today stamp and lands at the top of "recently added" next
 * to things you actually just got. The save date is the moment that song entered *your* collection;
 * the download is just when this app caught up. Only ever pulls the date backwards, so a track you
 * ripped years before saving it on Spotify keeps its acquisition date.
 */
export function songAddedIso(s: ApiSong): string | null {
  return oldestIso([s.spotifyAddedAtUtc, s.acquiredAtUtc]);
}

/** Effective "added to library" time for a song, as epoch ms (0 when unknown). */
export function songAddedTime(s: ApiSong): number {
  const iso = songAddedIso(s);
  return iso ? new Date(iso).getTime() : 0;
}

/** Most recent `lastPlayedAtUtc` across an album's songs, epoch ms (0 = never played). */
function albumLastPlayedTime(
  a: AlbumSummary,
  lastPlayedOf: (song: ApiSong) => string | null | undefined
): number {
  let max = 0;
  for (const s of a.songs) {
    const at = lastPlayedOf(s);
    const t = at ? Date.parse(at) : 0;
    if (t > max) max = t;
  }
  return max;
}

/** Albums with at least one play, most recently played first — the Overview's "Last played" shelf. */
export function sortAlbumsByLastPlayed(
  albums: readonly AlbumSummary[],
  // The row's own stamp goes stale at the first play; a caller that knows of later plays says so.
  lastPlayedOf: (song: ApiSong) => string | null | undefined = (song) => song.lastPlayedAtUtc
): AlbumSummary[] {
  return albums
    .map((album) => ({ album, at: albumLastPlayedTime(album, lastPlayedOf) }))
    .filter((d) => d.at > 0)
    .sort((a, b) => b.at - a.at)
    .map((d) => d.album);
}

// ── Organize-by grouping (Artist / Year) ───────────────────────────────────────

/** Sentinel key/label for songs missing the grouping dimension. */
export const UNKNOWN_GROUP = 'Unknown';

/** Aggregated view of all songs sharing a single artist or year. */
export interface GroupSummary {
  /** URL param value: artist name, or year as a string ("Unknown" for the missing bucket). */
  key: string;
  /** Display text. */
  label: string;
  /** Distinct `(artist::album)` pairs in the group. */
  albumCount: number;
  trackCount: number;
  /** Sum of fileSizeBytes across the group. */
  byteSize: number;
  /** Sum of durationSeconds across the group. */
  durationSeconds: number;
  /** Representative cover inputs for <Cover>. */
  coverArtist: string;
  coverTitle: string;
  coverUrl: string | null;
}

/**
 * Stable `(artist, album)` key for a song — `${artistLower}::${titleLower}`, the same shape the
 * server reports as {@link AlbumSummaryDto.nameKey}. Use it to build `/library?album=<key>`
 * deep-links from a single song; the library resolves that shape as well as a folder key.
 */
export function albumKeyForSong(song: ApiSong): string {
  const title = nonEmpty(song.album) ?? UNKNOWN_ALBUM;
  const artist = nonEmpty(song.albumArtist) ?? nonEmpty(song.artist) ?? UNKNOWN_ARTIST;
  return `${artist.toLowerCase()}::${title.toLowerCase()}`;
}

/** Display label used to group a song by artist — matches {@link buildArtistGroups}. */
export function artistLabelForSong(song: ApiSong): string {
  return nonEmpty(song.albumArtist) ?? nonEmpty(song.artist) ?? UNKNOWN_ARTIST;
}

/**
 * The artist names a song should be listed under in the Artists view: its discrete credited
 * artists (`artists`, ';'-joined by the enrichment pipeline) when known, else the single
 * `albumArtist ?? artist` label. A multi-artist track ("21 Savage; Travis Scott; Metro Boomin")
 * appears under each individual artist instead of one combined pseudo-artist.
 */
export function discreteArtistsForSong(song: ApiSong): string[] {
  const discrete = (song.artists ?? '')
    .split(';')
    .map((name) => name.trim())
    .filter((name) => name.length > 0);
  return discrete.length > 0 ? discrete : [artistLabelForSong(song)];
}

interface GroupAccumulator extends GroupSummary {
  albumKeys: Set<string>;
}

function finalizeGroups(map: Map<string, GroupAccumulator>): GroupSummary[] {
  return Array.from(map.values()).map(({ albumKeys, ...rest }) => ({
    ...rest,
    albumCount: albumKeys.size
  }));
}

/**
 * Group songs by individual artist ({@link discreteArtistsForSong}), sorted alphabetically.
 * A multi-artist track contributes to each of its credited artists' groups.
 *
 * With `primaryOnly`, only *lead* artists are surfaced: a credited artist is kept only if
 * they are the lead ({@link artistLabelForSong} — `albumArtist ?? artist`) on at least one
 * song. Featured-/guest-only artists who never lead a release are dropped, so the grid
 * shows album artists rather than every performer. A lead artist's card still aggregates
 * the tracks where they only feature.
 */
export function buildArtistGroups(
  songs: ApiSong[],
  opts?: { primaryOnly?: boolean }
): GroupSummary[] {
  const leadKeys = opts?.primaryOnly
    ? new Set(songs.map((s) => artistLabelForSong(s).toLowerCase()))
    : null;
  const map = new Map<string, GroupAccumulator>();
  for (const song of songs) {
    for (const label of discreteArtistsForSong(song)) {
      const key = label.toLowerCase();
      if (leadKeys && !leadKeys.has(key)) continue;
      let entry = map.get(key);
      if (!entry) {
        entry = {
          key: label,
          label,
          albumCount: 0,
          trackCount: 0,
          byteSize: 0,
          durationSeconds: 0,
          coverArtist: label,
          coverTitle: nonEmpty(song.album) ?? label,
          coverUrl: null,
          albumKeys: new Set()
        };
        map.set(key, entry);
      }
      entry.trackCount += 1;
      entry.byteSize += song.fileSizeBytes ?? 0;
      entry.durationSeconds += song.durationSeconds ?? 0;
      entry.albumKeys.add(albumKeyForSong(song));
      if (!entry.coverUrl) entry.coverUrl = coverUrlForSong(song);
    }
  }
  return finalizeGroups(map).sort((a, b) => a.label.localeCompare(b.label));
}

/**
 * Group songs by normalized multi-value genre ({@link genresForSong}), sorted alphabetically.
 * A track tagged `"Hip Hop; Rap"` contributes to both genres, case-folded across the library.
 */
export function buildGenreGroups(songs: readonly ApiSong[]): GroupSummary[] {
  const map = new Map<string, GroupAccumulator>();
  for (const song of songs) {
    for (const label of genresForSong(song)) {
      const key = label.toLowerCase();
      let entry = map.get(key);
      if (!entry) {
        entry = {
          key: label,
          label,
          albumCount: 0,
          trackCount: 0,
          byteSize: 0,
          durationSeconds: 0,
          coverArtist: artistLabelForSong(song),
          coverTitle: nonEmpty(song.album) ?? label,
          coverUrl: null,
          albumKeys: new Set()
        };
        map.set(key, entry);
      }
      entry.trackCount += 1;
      entry.byteSize += song.fileSizeBytes ?? 0;
      entry.durationSeconds += song.durationSeconds ?? 0;
      entry.albumKeys.add(albumKeyForSong(song));
      if (!entry.coverUrl) {
        const url = coverUrlForSong(song);
        if (url) {
          entry.coverUrl = url;
          entry.coverArtist = artistLabelForSong(song);
          entry.coverTitle = nonEmpty(song.album) ?? label;
        }
      }
    }
  }
  return finalizeGroups(map).sort((a, b) => a.label.localeCompare(b.label));
}

/**
 * Group songs by release decade (e.g. `"1990s"`, `"2000s"`) plus `"unknown"` for songs with no
 * year, sorted newest decade first with Unknown last.
 */
export function buildDecadeGroups(songs: readonly ApiSong[]): GroupSummary[] {
  const map = new Map<string, GroupAccumulator & { startYear: number | null }>();
  for (const song of songs) {
    const key = decadeKeyForYear(song.year);
    const isUnknown = key === 'unknown';
    const label = isUnknown ? UNKNOWN_GROUP : key;
    const startYear = isUnknown ? null : Math.floor((song.year as number) / 10) * 10;
    let entry = map.get(key);
    if (!entry) {
      entry = {
        key,
        label,
        startYear,
        albumCount: 0,
        trackCount: 0,
        byteSize: 0,
        durationSeconds: 0,
        coverArtist: artistLabelForSong(song),
        coverTitle: nonEmpty(song.album) ?? label,
        coverUrl: null,
        albumKeys: new Set()
      };
      map.set(key, entry);
    }
    entry.trackCount += 1;
    entry.byteSize += song.fileSizeBytes ?? 0;
    entry.durationSeconds += song.durationSeconds ?? 0;
    entry.albumKeys.add(albumKeyForSong(song));
    if (!entry.coverUrl) {
      const url = coverUrlForSong(song);
      if (url) {
        entry.coverUrl = url;
        entry.coverArtist = artistLabelForSong(song);
        entry.coverTitle = nonEmpty(song.album) ?? label;
      }
    }
  }
  return Array.from(map.values())
    .sort((a, b) => {
      if (a.startYear === null && b.startYear === null) return 0;
      if (a.startYear === null) return 1;
      if (b.startYear === null) return -1;
      return b.startYear - a.startYear;
    })
    .map(({ albumKeys, startYear: _startYear, ...rest }) => ({
      ...rest,
      albumCount: albumKeys.size
    }));
}

// ── One cover per album folder, for track rows ───────────────────────────────

/**
 * The album folder the library builder put this track in, or null for a row that takes no part in
 * {@link electFolderCovers}: one shared with you (its destination path is not published), one not
 * built, a soft-deleted one (the cover endpoint answers 404 for it), and the demo library's rows,
 * which are "built" in place — destination and source are one file, so no builder ever wrote a
 * cover into that folder.
 */
function builtFolderOf(song: ApiSong): string | null {
  const path = song.destinationPath;
  if (song.isBuilt !== true || !path || song.sharedByUserId || song.deletedAtUtc) return null;
  if (path === song.sourcePath) return null;
  // Split where the server would: a POSIX path only on "/", a Windows one on either separator.
  const cut = path.startsWith('/')
    ? path.lastIndexOf('/')
    : Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
  return cut > 0 ? path.slice(0, cut) : null;
}

/**
 * Which other song's cover each track row can show instead of asking for its own: for every row
 * whose picture is its album folder's, the id of the track standing in for that folder. Rows that
 * keep their own cover are absent.
 */
export function electFolderCovers(songs: readonly ApiSong[]): Map<number, number> {
  type Folder = {
    ids: number[];
    standIn: number | null;
    allHaveArt: boolean;
    anyReleased: boolean;
  };
  const folders = new Map<string, Folder>();
  for (const song of songs) {
    const key = builtFolderOf(song);
    if (key === null) continue;
    let folder = folders.get(key);
    if (!folder) {
      folder = { ids: [], standIn: null, allHaveArt: true, anyReleased: false };
      folders.set(key, folder);
    }
    folder.ids.push(song.id);
    if (folder.standIn === null && !song.hasMusicVideo) folder.standIn = song.id;
    if (!song.hasCoverArt) folder.allHaveArt = false;
    if (song.releaseClassification !== 'Unreleased') folder.anyReleased = true;
  }

  const coverIds = new Map<number, number>();
  for (const { ids, standIn, allHaveArt, anyReleased } of folders.values()) {
    if (standIn === null || !allHaveArt || !anyReleased) continue;
    for (const id of ids) if (id !== standIn) coverIds.set(id, standIn);
  }
  return coverIds;
}

/**
 * {@link electFolderCovers} over the most recent `fetchSongsIfChanged()`.
 *
 * Module state like {@link grantors}, and just as unreactive: rebuilt only when the whole list is
 * replaced, which is also when every row on screen becomes a new object and is rendered again. A
 * single row changing (a heart tap, a play) moves no track between folders, so it is left alone.
 */
let folderCoverIds: ReadonlyMap<number, number> = new Map();

function rememberFolderCovers(songs: readonly ApiSong[]): void {
  folderCoverIds = electFolderCovers(songs);
  const versions = new Map<number, string>();
  for (const song of songs) {
    if (song.coverVersion) versions.set(song.id, song.coverVersion);
  }
  setCoverVersions(versions);
}

/** Forget the shared row covers. Called from sign-out alongside the other client-side resets. */
export function resetFolderCovers(): void {
  folderCoverIds = new Map();
  resetCoverVersions();
}

/**
 * Cover URL for a song's row in a track list: {@link coverUrlForSong}, except that the tracks of
 * one album folder all name the same song (see {@link electFolderCovers}) and so load one image
 * between them. Pass {@link rowCoverFallbackForSong} to the same `<Cover>`.
 */
export function rowCoverUrlForSong(song: ApiSong): string | null {
  if (song.albumArt) return song.albumArt;
  if (!song.hasCoverArt) return null;
  const standInId = folderCoverIds.get(song.id) ?? song.id;
  return getSongCoverUrl(standInId, undefined, getCoverVersion(standInId));
}

/**
 * The row's own cover, as `<Cover>`'s second chance when {@link rowCoverUrlForSong} borrowed
 * another track's and that one fails to load — the stand-in was deleted since the list loaded, or
 * its folder has no image after all and its own art is unreadable. Null when nothing was borrowed,
 * so a row with its own URL fails exactly as before.
 */
export function rowCoverFallbackForSong(song: ApiSong): string | null {
  if (song.albumArt || !song.hasCoverArt || !folderCoverIds.has(song.id)) return null;
  return getSongCoverUrl(song.id, undefined, coverVersionOf(song));
}

/** What `GET /songs/changes` answers: a change to the list named, or without `at` a whole list. */
interface SongChangesResponse {
  /** What to name the list by next time. */
  etag?: string;
  songs: ApiSong[];
  grantors?: Grantor[];
  at?: number[];
  removed?: number[];
  check?: number;
}

/** What turns the rows held under `since` into the library of now. See {@link applySongChanges}. */
export interface SongChanges {
  since: string;
  etag: string | null;
  /** New and changed rows, and rows that moved. */
  songs: ApiSong[];
  /** Where each of {@link songs} stands in the new list, ascending. */
  at: number[];
  removed: number[];
  /** What {@link isListOf} compares; absent from a server that does not send it. */
  check?: number;
  /** Absent when they are the ones already held. */
  grantors?: Grantor[];
}

/**
 * Fetches the library songs, or with `etag` (the validator the caller's rows came with) only what
 * changed since those rows. One endpoint for every account type: it returns the caller's own rows
 * plus anything shared with them, scoped server-side from their grants. There is no client-side
 * library mode. A whole list replaces the grantors and folder covers kept here; for "not modified"
 * and for changes nothing here is touched, since only the caller knows which rows they apply to.
 */
export async function fetchSongsIfChanged(
  etag: string | null
): Promise<
  (Revalidated<ApiSong[]> & { grantors?: Grantor[] }) | { notModified: false; changes: SongChanges }
> {
  if (etag) {
    try {
      const answer = await requestJson<SongChangesResponse>(
        `/songs/changes?since=${encodeURIComponent(etag)}`
      );
      const { songs, at, removed = [], check, grantors: sharedBy } = answer;
      if (!at) return wholeList(answer, answer.etag ?? null);
      if (answer.etag === etag) return { notModified: true, etag };
      return {
        notModified: false,
        changes: {
          since: etag,
          etag: answer.etag ?? null,
          songs,
          at,
          removed,
          check,
          grantors: sharedBy
        }
      };
    } catch (err) {
      // A server from before this route: ask it as it always was asked.
      if (!(err instanceof ApiError && err.status === 404)) throw err;
    }
  }
  const result = await requestJsonIfChanged<SongsResponse>(LIBRARY_SONGS_PATH, etag);
  return result.notModified ? result : wholeList(result.data, result.etag);
}

function wholeList(list: Pick<SongsResponse, 'songs' | 'grantors'>, etag: string | null) {
  const songs = list.songs ?? [];
  return { notModified: false as const, data: songs, grantors: list.grantors ?? [], etag };
}

/** Keep the grantors (when given) and the folder covers that belong to `songs`. */
export function rememberSongs(songs: readonly ApiSong[], sharedBy?: Grantor[]): void {
  if (sharedBy) grantors = sharedBy;
  rememberFolderCovers(songs);
}

/** Keep updated grantors when the song rows themselves did not need to be replaced. */
export function rememberGrantors(sharedBy: Grantor[]): void {
  grantors = sharedBy;
}

/** `held` with the changes counted from it applied. */
export function applySongChanges(held: readonly ApiSong[], changes: SongChanges): ApiSong[] {
  const gone = new Set(changes.removed);
  for (const song of changes.songs) gone.add(song.id);
  const kept = held.filter((song) => !gone.has(song.id));
  const next: ApiSong[] = [];
  let from = 0;
  changes.songs.forEach((song, i) => {
    while (next.length < changes.at[i]) next.push(kept[from++]);
    next.push(song);
  });
  while (from < kept.length) next.push(kept[from++]);
  return next;
}

/** Whether `songs` are the server's list after the changes: the same songs, in the same order. */
export function isListOf(songs: readonly ApiSong[], { check }: SongChanges): boolean {
  if (check == null) return true;
  let own = 0;
  // A change that does not fit the rows held leaves gaps, so an entry can be missing here.
  for (const song of songs as readonly (ApiSong | undefined)[]) {
    own = Math.imul(own, 31) + (song?.id ?? 0);
  }
  // Wrapped to 32 bits, as the server's is.
  return Math.imul(own, 1) === check;
}

// ── Likes ────────────────────────────────────────────────────────────────────

/** Mark a song as liked. Idempotent — re-liking keeps the original timestamp. */
export async function likeSong(songId: number): Promise<{ id: number; likedAtUtc: string }> {
  const path = `/songs/${songId}/like`;
  return requestJson<{ id: number; likedAtUtc: string }>(path, { method: 'POST' });
}

export async function unlikeSong(songId: number): Promise<{ id: number; likedAtUtc: null }> {
  const path = `/songs/${songId}/like`;
  return requestJson<{ id: number; likedAtUtc: null }>(path, { method: 'DELETE' });
}
