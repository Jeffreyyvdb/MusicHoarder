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
  coverVersionOf,
  getCoverVersion,
  getSongCoverUrl,
  getSongStreamUrl,
  getSongVideoStreamUrl,
  isOwnCoverUrl,
  resetCoverVersions,
  setCoverVersions,
  toPlayerSong
} from '#lib/media-urls.ts';
import { fetchChatShareContext } from '#lib/share-client.ts';
import { API_PREFIX, LIBRARY_ALBUMS_PATH, LIBRARY_SONGS_PATH } from '#lib/library-requests.ts';
import { isRefusal } from '#lib/refusal.ts';
import type { LyricsProvenance, LyricsSyncStatus } from '#lib/types.ts';
import {
  parseCommandEvent,
  parseDevicesEvent,
  parseEventData,
  parseOverview,
  parseSessionEvent,
  parseStateResponse,
  type DeviceKind,
  type PlaybackCommandEvent,
  type PlaybackCommandRequest,
  type PlaybackDevice,
  type PlaybackOverview,
  type PlaybackSession,
  type PlaybackStateReport,
  type PlaybackStateResponse
} from '#lib/playback-sync/wire.ts';

export {
  catalogFullUrl,
  coverThumbUrl,
  coverUrlForSong,
  fetchChatShareContext,
  getSongCoverUrl,
  getSongStreamUrl,
  getSongVideoStreamUrl,
  isOwnCoverUrl,
  loginWithPasskey,
  PasskeyRefusedError,
  requestMagicLink,
  toPlayerSong,
  UnknownPasskeyError,
  type RequestLinkResult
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

export type ApiOverviewActivity = {
  id: string;
  kind: 'added' | 'matched' | 'review' | 'failed';
  at: string;
  time: string;
  subject:
    | { type: 'song'; songId: number; title: string; artist?: string | null }
    | { type: 'album'; album: string; artist?: string | null; count: number };
};

export interface ApiOverviewScan {
  scanId: string;
  totalFiles: number;
  processed: number;
  newFiles: number;
  changedFiles: number;
  skippedFiles: number;
  failedFiles: number;
  isComplete: boolean;
  startedAt: string;
  completedAt?: string | null;
}

export interface ApiOverviewEnrichment {
  runId: string;
  totalTracks: number;
  processed: number;
  enriched: number;
  failed: number;
  needsReview: number;
  isComplete: boolean;
  startedAt: string;
  completedAt?: string | null;
}

export interface ApiOverview {
  sourcePath: string;
  destinationPath: string;
  scan?: ApiOverviewScan | null;
  enrichment?: ApiOverviewEnrichment | null;
  job: {
    status: 'running' | 'completed';
    startedAt: string;
    tracksDiscovered: number;
    tracksProcessed: number;
    tracksFingerprinted: number;
    tracksEnriched: number;
    tracksBuildEligible: number;
    tracksCopied: number;
    tracksReview: number;
    tracksFailed: number;
  };
  recentActivity: ApiOverviewActivity[];
}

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

interface SongsResponse {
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

/**
 * Error thrown by {@link requestJson} for any non-2xx response. Carries the machine-readable
 * `code` from the API's `{ error, message }` body (e.g. "spotify_editorial_blocked",
 * "invalid_url", "demo_read_only"), or a problem body's `errorCode` (e.g.
 * "request_quota_exceeded"), so callers can branch on the failure kind, while `.message` stays the
 * human-readable text for banners. `code` is null when the body named neither.
 */
export interface ApiErrorDiagnostics {
  /** API path that failed, kept for developer diagnostics rather than user-facing copy. */
  path?: string | null;
  /** Raw response payload or technical detail, kept for developer diagnostics. */
  detail?: string | null;
}

export class ApiError extends Error {
  readonly code: string | null;
  readonly status: number;
  readonly path: string | null;
  readonly detail: string | null;
  constructor(
    message: string,
    code: string | null,
    status: number,
    diagnostics?: ApiErrorDiagnostics
  ) {
    super(message);
    this.name = 'ApiError';
    this.code = code;
    this.status = status;
    this.path = diagnostics?.path ?? null;
    this.detail = diagnostics?.detail ?? null;
  }
}

const PERMISSION_CODES = new Set([
  'demo_read_only',
  'member_write_denied',
  'capability_required',
  'admin_required'
]);

/**
 * True when the request failed because this account may not do it at all — a 403 or one of the
 * API's permission codes. Retrying cannot succeed, so a screen should explain instead of offering
 * a Retry. 401 (signed out) is deliberately not included: signing in again does fix that one.
 */
export function isPermissionError(err: unknown): boolean {
  if (!(err instanceof ApiError)) return false;
  return err.status === 403 || (err.code != null && PERMISSION_CODES.has(err.code));
}

async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const method = (init?.method ?? 'GET').toUpperCase();
  const isBodyMethod = method !== 'GET' && method !== 'HEAD';
  const isFormData = typeof FormData !== 'undefined' && init?.body instanceof FormData;

  const response = await fetch(`${API_PREFIX}${path}`, {
    ...init,
    headers:
      isBodyMethod && !isFormData
        ? {
            'content-type': 'application/json',
            ...(init?.headers ?? {})
          }
        : init?.headers,
    cache: 'no-store'
  });

  await throwIfFailed(path, response);
  return (await response.json()) as T;
}

async function requestVoid(
  path: string,
  init?: RequestInit,
  fallbackMessage?: string
): Promise<void> {
  const response = await fetch(`${API_PREFIX}${path}`, {
    ...init,
    ...(init?.body !== undefined
      ? {
          headers: {
            'content-type': 'application/json',
            ...(init.headers ?? {})
          }
        }
      : {}),
    cache: 'no-store'
  });

  await throwIfFailed(path, response, fallbackMessage);
}

const KNOWN_ERROR_MESSAGES: Record<string, string> = {
  // The demo account is read-only: every mutation is rejected with this code by the API's
  // DemoReadOnlyMiddleware. Surface a human message instead of the raw error code.
  demo_read_only: 'This action is disabled — the demo account is read-only.',
  // A member tried something their account is not allowed to do at all.
  member_write_denied: 'This action is only available to an administrator.',
  // A capability the admin has not granted (or has since revoked).
  capability_required:
    'Your account does not have access to that. Ask an administrator to enable it.',
  admin_required: 'Only an administrator can do that.',
  unauthenticated: 'Please sign in to continue.',
  rate_limited: 'Too many requests. Please wait a moment and try again.',
  // People invites and capability management (FriendsEndpoints).
  email_required: 'Enter a valid email address.',
  email_is_owner_or_demo:
    'That email belongs to the server owner or demo account and cannot be invited.',
  frontend_base_url_not_configured:
    'The server does not have a public web address configured for invite links.',
  invite_state_changed:
    'This invite was already accepted, revoked, or replaced. Refresh and try again.',
  send_failed: 'Could not send the email. Check your email configuration and try again.',
  last_admin: 'Someone has to stay an administrator.',
  cannot_change_own_capabilities: 'You cannot change your own access.',
  cannot_promote_disabled_account: 'A removed account cannot be made an administrator.',
  unknown_capability: 'That permission is not recognized by this server.',
  invalid_scope: 'Choose a valid share scope.',
  artist_required: 'Enter the artist name.',
  album_required: 'Enter the album title.'
};

/** Look up the plain-language user message for a known API error code, if one is cataloged. */
export function knownErrorMessage(code: string | null | undefined): string | null {
  if (!code || !Object.hasOwn(KNOWN_ERROR_MESSAGES, code)) return null;
  return KNOWN_ERROR_MESSAGES[code];
}

function statusFallbackMessage(status: number): string {
  switch (status) {
    case 400:
      return 'The request could not be completed. Check your input and try again.';
    case 401:
      return 'Please sign in to continue.';
    case 403:
      return 'You do not have permission to do that.';
    case 404:
      return 'The requested item could not be found.';
    case 408:
      return 'The request timed out. Try again in a moment.';
    case 409:
      return 'This action could not be completed because of a conflict. Refresh and try again.';
    case 429:
      return 'Too many requests. Please wait a moment and try again.';
    case 502:
    case 503:
    case 504:
      return 'The server is temporarily unavailable. Try again in a moment.';
    default:
      if (status >= 500) {
        return 'The server could not complete this request. Try again in a moment.';
      }
      if (status >= 400) {
        return 'The request could not be completed. Try again.';
      }
      return 'Could not complete this request. Try again in a moment.';
  }
}

/** Turn a non-2xx response into the {@link ApiError} every caller expects. */
async function throwIfFailed(
  path: string,
  response: Response,
  fallbackMessage?: string
): Promise<void> {
  if (!response.ok) {
    let userMessage = '';
    let code: string | null = null;
    let rawDetail: string | null = null;

    try {
      const rawText = await response.text();
      if (rawText.trim().length > 0) {
        rawDetail = rawText;
        const parsed: unknown = JSON.parse(rawText);
        if (parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed)) {
          const body = parsed as Record<string, unknown>;
          if (typeof body.error === 'string') code = body.error;
          if (code === null && typeof body.errorCode === 'string') code = body.errorCode;

          if (code !== null && Object.hasOwn(KNOWN_ERROR_MESSAGES, code)) {
            throw new ApiError(KNOWN_ERROR_MESSAGES[code], code, response.status, {
              path,
              detail: rawDetail
            });
          }

          // A problem-details body (a refused request: 409 for no hosted storage, for a full quota,
          // for a Spotify source) names its kind in `errorCode` instead of `error`, and its `detail`
          // is the sentence to show.
          const problemDetail =
            typeof body.error !== 'string' &&
            typeof body.detail === 'string' &&
            body.detail.trim().length > 0
              ? body.detail.trim()
              : null;
          const bodyMessage =
            typeof body.message === 'string' && body.message.trim().length > 0
              ? body.message.trim()
              : null;

          userMessage =
            bodyMessage ??
            problemDetail ??
            (typeof body.error === 'string' && body.error.trim().length > 0
              ? body.error.replaceAll('_', ' ')
              : '');
        }
      }
    } catch (err) {
      if (err instanceof ApiError) throw err;
      // Ignore parse errors — fall through to the plain-language status message while keeping rawDetail.
    }

    throw new ApiError(
      userMessage || fallbackMessage || statusFallbackMessage(response.status),
      code,
      response.status,
      { path, detail: rawDetail }
    );
  }
}

/**
 * The answer to a request that offered the server the validator of a copy already held: either the
 * rows again with the validator they now carry, or word that the held copy is still current.
 */
export type Revalidated<T> =
  | { notModified: false; data: T; etag: string | null }
  /** `etag` is the validator that was sent — the copy this answer is about. */
  | { notModified: true; etag: string };

/**
 * GET a list, saying which copy of it is already held. The API answers the two library lists with
 * `304` and no body when that copy is current, which spares downloading and parsing the whole
 * library to learn that nothing changed.
 *
 * `cache: "no-store"` stays: the browser then hands the bare 304 to this code instead of
 * answering from an HTTP cache of its own, so the only copy of the rows is the one the caller
 * holds in memory and the validator can never outlive it. Pass `null` when no copy is held — the
 * request is then unconditional, and a 304 to it is an error rather than "keep what you have".
 */
async function requestJsonIfChanged<T>(path: string, etag: string | null): Promise<Revalidated<T>> {
  const response = await fetch(`${API_PREFIX}${path}`, {
    headers: etag ? { 'if-none-match': etag } : undefined,
    cache: 'no-store'
  });

  if (response.status === 304) {
    if (etag) return { notModified: true, etag };
    throw new ApiError('Could not refresh this view right now. Try again in a moment.', null, 304, {
      path,
      detail: '304 to a request that named no copy'
    });
  }
  await throwIfFailed(path, response);
  return {
    notModified: false,
    data: (await response.json()) as T,
    etag: response.headers.get('etag')
  };
}

// The running build's version (clean semver, matching the GitHub release / Docker tag). Accepts an
// optional fetch so the root layout load can pass SvelteKit's instance (required during SSR).
export async function getVersion(fetchFn: typeof fetch = fetch, timeoutMs = 3000): Promise<string> {
  const response = await fetchFn(`${API_PREFIX}/api/version`, {
    cache: 'no-store',
    signal: AbortSignal.timeout(timeoutMs)
  });
  await throwIfFailed('/api/version', response);
  const body = (await response.json()) as { version: string };
  return body.version;
}

// Running build vs latest published release, from the backend's cached GitHub check. `latest` is null
// until the first successful poll (or when the check is disabled / GitHub is unreachable), in which
// case `updateAvailable` is false and no banner shows.
export interface LatestVersionInfo {
  current: string;
  latest: string | null;
  updateAvailable: boolean;
  releaseUrl: string | null;
  publishedAt: string | null;
}

export async function fetchLatestVersion(): Promise<LatestVersionInfo> {
  const response = await fetch(`${API_PREFIX}/api/version/latest`, { cache: 'no-store' });
  await throwIfFailed('/api/version/latest', response);
  return (await response.json()) as LatestVersionInfo;
}

export type NormalizedEnrichmentStatus =
  | 'pending'
  | 'processing'
  | 'complete'
  | 'failed'
  | 'needsreview';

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
}

function albumsPath(query: AlbumQuery): string {
  const params = new URLSearchParams();
  if (query.builtOnly === false) params.set('builtOnly', 'false');
  if (query.merge === false) params.set('merge', 'false');
  if (query.artist) params.set('artist', query.artist);
  if (query.year) params.set('year', query.year);
  if (query.unreleased) params.set('unreleased', 'true');
  return `${LIBRARY_ALBUMS_PATH}${params.size > 0 ? `?${params}` : ''}`;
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

/** Effective "added to library" time for a song, as epoch ms (0 when unknown). */
export function songAddedTime(s: ApiSong): number {
  const iso = songAddedIso(s);
  return iso ? new Date(iso).getTime() : 0;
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

function albumKeyOf(song: ApiSong): string {
  return albumKeyForSong(song);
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
      entry.albumKeys.add(albumKeyOf(song));
      if (!entry.coverUrl) entry.coverUrl = coverUrlForSong(song);
    }
  }
  return finalizeGroups(map).sort((a, b) => a.label.localeCompare(b.label));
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

export async function fetchOverview(): Promise<ApiOverview> {
  return requestJson<ApiOverview>('/overview');
}

// ── Storage usage (sidebar bar + breakdown dialog) ──────────────────────────
// Measured on disk by the API's background walk of every managed folder; see
// MusicHoarder.Api/Storage. Keys are strings so a new server-side bucket never breaks a client.
export type StorageCategoryKey =
  | 'library'
  | 'source'
  | 'staging'
  | 'synced'
  | 'soulseekStaging'
  | 'videos'
  | 'covers'
  | 'thumbnailCache'
  | 'playlists'
  | 'untracked'
  | 'temp'
  | 'other';
export type StorageOriginKey =
  | 'spotifyLiked'
  | 'spotifyPlaylist'
  | 'deezerPlaylist'
  | 'youtubePlaylist'
  | 'directUrl'
  | 'albumCompletion'
  | 'artistRelease'
  | 'otherDownload'
  | 'synced'
  | 'local';
export interface StorageBucket<K extends string = string> {
  key: K;
  bytes: number;
  files: number;
}
export interface StorageVolume {
  samplePath: string;
  totalBytes: number;
  freeBytes: number;
}
export interface StorageRoot {
  key: string;
  path: string;
  exists: boolean;
  walked: boolean;
  skipped: string | null;
  bytes: number;
  files: number;
  untrackedAudioBytes: number;
  untrackedAudioFiles: number;
  durationMs: number;
}
export interface StorageUsageSnapshot {
  computedAtUtc: string;
  durationMs: number;
  managedBytes: number;
  capacityBytes: number;
  freeBytes: number;
  volumes: StorageVolume[];
  roots: StorageRoot[];
  categories: StorageBucket<StorageCategoryKey>[];
  origins: StorageBucket<StorageOriginKey>[];
  duplicates: { bytes: number; tracks: number };
  lyrics: { approxTextBytes: number; tracksWithLyrics: number };
  reclaimable: {
    stagedSourceBytes: number;
    stagedSourceTracks: number;
    unavailableReason: string | null;
  };
}
export interface StorageUsageResponse {
  computing: boolean;
  snapshot: StorageUsageSnapshot | null;
  lastError: string | null;
}

export async function fetchStorageUsage(): Promise<StorageUsageResponse> {
  return requestJson<StorageUsageResponse>('/storage');
}

/** Asks the API to measure again. 409 (already measuring) surfaces as an ApiError. */
export async function refreshStorageUsage(): Promise<StorageUsageResponse> {
  return requestJson<StorageUsageResponse>('/storage/refresh', { method: 'POST' });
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
 * Fetches the library songs conditionally: `etag` is the validator the caller's rows came with.
 * One endpoint for every account type: it returns the caller's own rows plus anything shared
 * with them, scoped server-side from their grants. There is no client-side library mode.
 * On "not modified" nothing here is touched — the grantors are part of the same response,
 * so the copy from the load that produced those rows still describes them.
 */
export async function fetchSongsIfChanged(etag: string | null): Promise<Revalidated<ApiSong[]>> {
  const result = await requestJsonIfChanged<SongsResponse>(LIBRARY_SONGS_PATH, etag);
  if (result.notModified) return result;
  grantors = result.data.grantors ?? [];
  rememberFolderCovers(result.data.songs ?? []);
  return { ...result, data: result.data.songs ?? [] };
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

// ── Playback sync ("Connect": one session per account, one active device) ──────
// The wire types and their validation live in $lib/playback-sync/wire.ts; these are just the four
// calls. Every one is refused for the demo account, and a
// shipped API without the feature answers 404 — the store treats both as "feature off".

/** The account's session and its reachable devices, as they stand now. */
export async function fetchPlayback(): Promise<PlaybackOverview> {
  const raw = await requestJson<unknown>('/api/playback');
  return parseOverview(raw) ?? { session: null, devices: [] };
}

/** This device's report: a claim after a local play intent, else an update while it is active. */
export async function reportPlaybackState(
  report: PlaybackStateReport
): Promise<PlaybackStateResponse> {
  const raw = await requestJson<unknown>('/api/playback/state', {
    method: 'POST',
    body: JSON.stringify(report)
  });
  return parseStateResponse(raw);
}

/**
 * Ask the device holding the session (or, for `transfer`, the named one) to do something. Resolves
 * with the command id once the server has pushed it; whether it LANDED shows up later, as a session
 * whose `lastCommandId` is this id. 409 `device_offline` / `not_active_device` and 404 `no_session`
 * surface as an {@link ApiError} with that code.
 */
export async function sendPlaybackCommand(request: PlaybackCommandRequest): Promise<string> {
  const raw = await requestJson<{ commandId?: unknown }>('/api/playback/command', {
    method: 'POST',
    body: JSON.stringify(request)
  });
  if (typeof raw?.commandId !== 'string' || raw.commandId.length === 0) {
    throw new ApiError('The server did not return a command id.', null, 502);
  }
  return raw.commandId;
}

/** Who is listening on a playback stream, as its query string carries it. */
export interface PlaybackStreamDevice {
  deviceId: string;
  installId: string | null;
  name: string;
  kind: DeviceKind;
}

export interface PlaybackStreamHandlers {
  /** The first message of every connection: it replaces everything the client knew. */
  onSnapshot: (overview: PlaybackOverview) => void;
  onSession: (session: PlaybackSession) => void;
  onDevices: (devices: PlaybackDevice[]) => void;
  /** Only ever this device's own commands. */
  onCommand: (command: PlaybackCommandEvent) => void;
  /** The browser gave up on the connection; it is opened again after `retryInMs`. */
  onDown?: (retryInMs: number) => void;
}

export const PLAYBACK_STREAM_MIN_BACKOFF_MS = 1_000;
export const PLAYBACK_STREAM_MAX_BACKOFF_MS = 30_000;

/** 1 s, 2 s, 4 s … 30 s: the wait before reopening a stream the browser closed. */
export function nextStreamBackoff(previousMs: number): number {
  if (previousMs <= 0) return PLAYBACK_STREAM_MIN_BACKOFF_MS;
  return Math.min(PLAYBACK_STREAM_MAX_BACKOFF_MS, previousMs * 2);
}

export function playbackStreamUrl(device: PlaybackStreamDevice): string {
  const params = new URLSearchParams({
    deviceId: device.deviceId,
    name: device.name,
    kind: device.kind,
    client: 'web'
  });
  if (device.installId) params.set('installId', device.installId);
  return `${API_PREFIX}/api/playback/stream?${params}`;
}

/** `EventSource.CLOSED`, spelled out so this module never needs the global at import time. */
const EVENT_SOURCE_CLOSED = 2;

interface ReconnectingEventSourceOptions {
  createEventSource?: (url: string) => EventSource;
  setTimer?: (fn: () => void, ms: number) => ReturnType<typeof setTimeout>;
  clearTimer?: (timer: ReturnType<typeof setTimeout>) => void;
}

function openReconnectingEventSource(
  url: string,
  attach: (es: EventSource, resetBackoff: () => void) => void,
  options: ReconnectingEventSourceOptions & {
    onDown?: (retryInMs: number) => void;
  } = {}
): () => void {
  const create = options.createEventSource ?? ((u: string) => new EventSource(u));
  const setTimer = options.setTimer ?? ((fn: () => void, ms: number) => setTimeout(fn, ms));
  const clearTimer =
    options.clearTimer ?? ((timer: ReturnType<typeof setTimeout>) => clearTimeout(timer));
  let source: EventSource | null = null;
  let retryTimer: ReturnType<typeof setTimeout> | null = null;
  let backoff = 0;
  let closed = false;

  const resetBackoff = () => {
    backoff = 0;
  };

  const connect = () => {
    retryTimer = null;
    if (closed) return;
    const es = create(url);
    source = es;
    attach(es, resetBackoff);
    es.onerror = () => {
      // Still CONNECTING: the browser is already retrying on its own.
      if (es.readyState !== EVENT_SOURCE_CLOSED) return;
      es.close();
      if (closed || source !== es) return;
      source = null;
      backoff = nextStreamBackoff(backoff);
      options.onDown?.(backoff);
      retryTimer = setTimer(connect, backoff);
    };
  };

  connect();
  return () => {
    closed = true;
    if (retryTimer) clearTimer(retryTimer);
    retryTimer = null;
    source?.close();
    source = null;
  };
}

/**
 * Open the account's playback stream through the same-origin proxy (no CORS, the session cookie
 * rides along) and keep it open. Each server event has its own `event:` name, so each gets its own
 * listener; a payload that fails validation is dropped rather than handed on.
 *
 * `EventSource` reconnects by itself after a dropped connection — and after the server's routine
 * end of every stream (it closes each one after a few minutes, sending `retry:` ~1 s with the
 * snapshot, so a vanished client does not stay listed): the `error` it fires then is still
 * CONNECTING, so that is left to the browser, with no backoff and no `onDown`. What it does NOT
 * do is retry an HTTP error (a proxy 504 while the API restarts, a 401 once the session is
 * revoked): it closes for good. That case is retried here, backing off 1 s → 30 s, and the
 * backoff resets once a snapshot proves the stream works.
 * The server's 15 s `ping` exists to keep proxies and Node's fetch from timing the stream out;
 * nothing listens for it. Returns the close function.
 */
export function openPlaybackStream(
  device: PlaybackStreamDevice,
  handlers: PlaybackStreamHandlers,
  options: ReconnectingEventSourceOptions = {}
): () => void {
  const data = (event: Event) => parseEventData((event as MessageEvent).data);

  return openReconnectingEventSource(
    playbackStreamUrl(device),
    (es, resetBackoff) => {
      es.addEventListener('snapshot', (event) => {
        const overview = parseOverview(data(event));
        if (!overview) return;
        resetBackoff();
        handlers.onSnapshot(overview);
      });
      es.addEventListener('session', (event) => {
        const session = parseSessionEvent(data(event));
        if (session) handlers.onSession(session);
      });
      es.addEventListener('devices', (event) => {
        const devices = parseDevicesEvent(data(event));
        if (devices) handlers.onDevices(devices);
      });
      es.addEventListener('command', (event) => {
        const command = parseCommandEvent(data(event));
        if (command) handlers.onCommand(command);
      });
    },
    {
      ...options,
      onDown: handlers.onDown ? (ms) => handlers.onDown?.(ms) : undefined
    }
  );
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

// ── Enrichment controller types ───────────────────────────────────────────────

export interface StepSnapshot {
  status: string;
  isPaused: boolean;
}

/** Real-time progress snapshot emitted by the SSE stream and the status endpoint. */
export interface ProgressSnapshot {
  status: string;
  jobId: string | null;
  startedAt: string | null;
  completedAt: string | null;
  isComplete: boolean;
  discovered: number;
  scanned: number;
  fingerprinted: number;
  enriched: number;
  needsReview: number;
  built: number;
  failed: number;
  scan: StepSnapshot;
  fingerprint: StepSnapshot;
  enrich: StepSnapshot;
  build: StepSnapshot;
  downloaded?: number;
  download?: StepSnapshot | null;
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

/**
 * Stops EVERY running step (scan, fingerprint, enrich, build, download, purge) — the endpoint has no
 * per-step form — and drains the enrichment queue. Nothing is paused afterwards: auto-scan and new
 * downloads can start the steps again. A build stopped mid-copy can leave its temporary file in the
 * destination folder.
 */
export async function cancelJob(): Promise<{ message: string }> {
  return requestJson<{ message: string }>('/api/enrichment/cancel', { method: 'POST' });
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

export type PipelineStep = 'scan' | 'fingerprint' | 'enrich' | 'build' | 'download';

/**
 * Pause one step: sets its paused flag (auto-triggers skip it) and cancels its in-flight job. Scan,
 * fingerprint and build jobs wind down and report Paused; enrichment workers instead hold their
 * queue and wait, so a paused Enrich step keeps reporting Running with `isPaused` set.
 */
export async function pauseStep(step: PipelineStep): Promise<{ message: string }> {
  return requestJson<{ message: string }>(`/api/enrichment/pause?step=${step}`, { method: 'POST' });
}

/** Clear a step's paused flag. It does not start a job — the next auto-trigger does. */
export async function resumeStep(step: PipelineStep): Promise<{ message: string }> {
  return requestJson<{ message: string }>(`/api/enrichment/resume?step=${step}`, {
    method: 'POST'
  });
}

export interface LibraryAvailability {
  sourceAvailable: boolean;
  destinationAvailable: boolean;
  sourceDirectory: string;
  destinationDirectory: string;
  checkedAtUtc: string;
}

export async function fetchLibraryAvailability(): Promise<LibraryAvailability> {
  return requestJson<LibraryAvailability>('/api/enrichment/library-availability');
}

/**
 * Opens an SSE connection to `/api/enrichment/progress`.
 * Calls `onSnapshot` for every event, and `onClose` when the server closes
 * the stream (job completed) or a connection error occurs.
 *
 * Returns a cleanup function that closes the EventSource.
 */
export function openProgressStream(
  onSnapshot: (snapshot: ProgressSnapshot) => void,
  onClose?: () => void
): () => void {
  const es = new EventSource(`${API_PREFIX}/api/enrichment/progress`);

  let parseFailures = 0;
  es.onmessage = (event) => {
    try {
      onSnapshot(JSON.parse(event.data as string) as ProgressSnapshot);
      parseFailures = 0;
    } catch {
      parseFailures += 1;
      console.warn(`progress stream: dropped malformed snapshot (${parseFailures})`);
      if (parseFailures >= 3) {
        es.close();
        onClose?.(); // callers already treat onClose as "stream ended" and refetch status
      }
    }
  };

  es.onerror = () => {
    es.close();
    onClose?.();
  };

  return () => es.close();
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
 *
 * Each row used to ask for `/songs/{its own id}/cover`, so the twelve tracks of one album were
 * twelve URLs: a request and an image decode per row for a single picture, all of it paid while
 * scrolling. They are one picture because of how the server answers for a built track — the
 * `cover/folder/front.*` image in its destination folder wins over the file's embedded art
 * (`CoverArtResolver`), and the builder writes that `cover.*` into every album folder it finds art
 * for — so those rows can share one URL, and one cache entry.
 *
 * The list does not say whether a folder has that image, and without it every track answers with
 * its own embedded picture. So a folder shares only when nothing in the list hints that it is
 * missing, and each rule below falls back to the row's own id, which is always right:
 *
 * - Every built track in the folder is flagged as having art. Writing a folder cover flags all of
 *   them (`DestinationCoverFlagger`), so one unflagged track means no image was written there.
 * - At least one of them is not unreleased material. The builder files an artist's unreleased
 *   tracks together in one folder and writes no cover into it, because they are unrelated
 *   recordings; `releaseClassification` reads "Unreleased" for every such row.
 *
 * The first track in list order stands in for the rest, so the choice is stable from one load to
 * the next — skipping any with a music video, whose thumbnail is the cover of last resort for a
 * track with no art and must not become its album's picture. Album cards are not involved: they
 * show the server-elected `coverSongId`.
 *
 * What the list cannot rule out is a folder with no image whose tracks are nevertheless all
 * flagged (art embedded in each, and the folder cover never written or since removed). Its rows
 * show the stand-in's embedded picture rather than their own. Only the server can close that, by
 * saying which cover a row resolves to; until it does, do not loosen the rules above.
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
 *
 * Rows only, because a `<Cover>` can fall back when a borrowed image fails to load. The player
 * keeps {@link coverUrlForSong}: its one URL per song also goes to the lock screen and into the
 * saved session, where there is no second chance.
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

/** Someone you can chat with. `email` is only sent to administrators. */
export interface ChatPerson {
  id: string;
  name: string;
  email?: string | null;
  isAdmin: boolean;
}

/** A song or album carried by a share link. `token` is null once the link was revoked. */
export interface ChatShare {
  token: string | null;
  scope: 'Song' | 'Album';
  songId: number;
  title: string;
  artist?: string | null;
  album?: string | null;
  year?: number | null;
  hasCover: boolean;
  revoked: boolean;
  /** The viewer owns the song: play it from their own library rather than through the link. */
  ownedByViewer: boolean;
  ownerName?: string | null;
}

export interface ChatLink {
  url: string;
  provider?: 'spotify' | 'youtube' | null;
  kind?: string | null;
  title?: string | null;
  subtitle?: string | null;
  imageUrl?: string | null;
  /** A Spotify track the viewer already has: the song to play instead. */
  librarySongId?: number | null;
}

export type ChatMessageKind = 'text' | 'share' | 'link' | 'shareOpened';

export interface ChatMessage {
  id: number;
  conversationId: string;
  senderId: string;
  mine: boolean;
  kind: ChatMessageKind;
  text?: string | null;
  share?: ChatShare | null;
  link?: ChatLink | null;
  /** A server-written line shown with the message (why a share-link open is in your chats). */
  notice?: string | null;
  createdAtUtc: string;
  /** The message this one answers, as you see it (without its own `replyTo`). */
  replyTo?: ChatMessage | null;
}

export interface ChatConversation {
  id: string;
  /** The other people in it — never you. */
  members: ChatPerson[];
  lastMessage?: ChatMessage | null;
  unreadCount: number;
  lastMessageAtUtc: string;
  lastReadAtUtc?: string | null;
  /** How far the other person has read, in a direct chat: what "Seen" is decided from. */
  peerLastReadAtUtc?: string | null;
}

export interface ChatMessagePage {
  messages: ChatMessage[];
  hasMore: boolean;
}

/** What to send: text, and at most one of a song/album of yours or a link. */
export interface ChatDraft {
  text?: string | null;
  url?: string | null;
  songId?: number | null;
  scope?: 'song' | 'album' | null;
  skin?: string | null;
  /** A message in the same conversation this one answers (sending into one conversation only). */
  replyToId?: number | null;
}

export async function fetchChatPeople(): Promise<ChatPerson[]> {
  return requestJson<ChatPerson[]>('/api/chat/people');
}

export async function fetchChatConversations(): Promise<ChatConversation[]> {
  return requestJson<ChatConversation[]>('/api/chat/conversations');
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

export async function markChatRead(conversationId: string): Promise<void> {
  await requestJson<unknown>(`/api/chat/conversations/${encodeURIComponent(conversationId)}/read`, {
    method: 'POST'
  });
}

/** The chat stream (server-sent events), through the same-origin proxy. */
export const CHAT_STREAM_URL = `${API_PREFIX}/api/chat/stream`;

export interface ChatStreamHandlers {
  /** The stream (re)opened: anything may have happened while it was down, so re-read. */
  onReady: () => void;
  onMessage: (event: { conversationId: string; messageId: number }) => void;
  onRead: (event: { conversationId: string; userId: string; lastReadAtUtc: string }) => void;
}

/**
 * Open the account's chat stream and keep it open — the same arrangement as
 * {@link openPlaybackStream}: `EventSource` reconnects by itself after the server's routine end of
 * each stream, and an HTTP error (which it never retries) is retried here with the same backoff.
 * Events only say what changed; the handlers re-read. Returns the close function.
 */
export function openChatStream(
  handlers: ChatStreamHandlers,
  options: ReconnectingEventSourceOptions = {}
): () => void {
  const record = (event: Event): Record<string, unknown> | null => {
    const value = parseEventData((event as MessageEvent).data);
    return value && typeof value === 'object' ? (value as Record<string, unknown>) : null;
  };

  return openReconnectingEventSource(
    CHAT_STREAM_URL,
    (es, resetBackoff) => {
      es.addEventListener('ready', () => {
        resetBackoff();
        handlers.onReady();
      });
      es.addEventListener('message', (event) => {
        const body = record(event);
        if (typeof body?.conversationId === 'string' && typeof body.messageId === 'number') {
          handlers.onMessage({ conversationId: body.conversationId, messageId: body.messageId });
        }
      });
      es.addEventListener('read', (event) => {
        const body = record(event);
        if (
          typeof body?.conversationId === 'string' &&
          typeof body.userId === 'string' &&
          typeof body.lastReadAtUtc === 'string'
        ) {
          handlers.onRead({
            conversationId: body.conversationId,
            userId: body.userId,
            lastReadAtUtc: body.lastReadAtUtc
          });
        }
      });
    },
    options
  );
}

// ── Push notifications ───────────────────────────────────────────────────────

export interface PushConfig {
  enabled: boolean;
  publicKey?: string | null;
  /** The iPhone app the server can notify (by bundle id), or null when it can notify none. */
  apns?: { bundleId: string } | null;
}

export async function fetchPushConfig(): Promise<PushConfig> {
  return requestJson<PushConfig>('/api/push/config');
}

/** Saves this browser's subscription (the shape of `PushSubscription.toJSON()`) for `userId`, which must still be the one signed in. */
export async function savePushSubscription(
  subscription: PushSubscriptionJSON,
  userId: string
): Promise<void> {
  return requestVoid(
    '/api/push/subscriptions',
    {
      method: 'POST',
      body: JSON.stringify({ ...subscription, userId })
    },
    'Could not turn on notifications. Try again in a moment.'
  );
}

/** Throws when the server did not forget it, so "off" is never shown for a device still notified. */
export async function removePushSubscription(endpoint: string): Promise<void> {
  return requestVoid(
    '/api/push/unsubscribe',
    {
      method: 'POST',
      body: JSON.stringify({ endpoint }),
      keepalive: true
    },
    'Could not turn off notifications. Try again in a moment.'
  );
}

/** What the iPhone app's `Push` plugin got from Apple's push service when it registered. */
export interface PushDevice {
  token: string;
  environment: 'production' | 'development';
  bundleId: string;
  /** The account it is meant for; the server refuses it when another one is signed in by then. */
  userId: string;
}

/** Saves the iPhone app's device token for the signed-in account. */
export async function savePushDevice(device: PushDevice): Promise<void> {
  return requestVoid(
    '/api/push/devices',
    {
      method: 'POST',
      body: JSON.stringify(device)
    },
    'Could not turn on notifications. Try again in a moment.'
  );
}

/** Throws when the server did not forget it, as {@link removePushSubscription} does. */
export async function removePushDevice(token: string): Promise<void> {
  return requestVoid(
    '/api/push/devices/remove',
    {
      method: 'POST',
      body: JSON.stringify({ token }),
      keepalive: true
    },
    'Could not turn off notifications. Try again in a moment.'
  );
}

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

/** Mark a song as liked. Idempotent — re-liking keeps the original timestamp. */
export async function likeSong(songId: number): Promise<{ id: number; likedAtUtc: string }> {
  const path = `/songs/${songId}/like`;
  return requestJson<{ id: number; likedAtUtc: string }>(path, { method: 'POST' });
}

export async function unlikeSong(songId: number): Promise<{ id: number; likedAtUtc: null }> {
  const path = `/songs/${songId}/like`;
  return requestJson<{ id: number; likedAtUtc: null }>(path, { method: 'DELETE' });
}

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

export type PlaylistSourceType = 'spotifyLiked' | 'spotifyPlaylist' | 'deezer' | 'youtube';

// The collected remote playlist a playlist follows. Its tracks play first, in the remote order.
export interface PlaylistSource {
  id: number;
  type: PlaylistSourceType;
  name: string;
  imageUrl?: string | null;
  url?: string | null;
  autoSync: boolean;
  lastSyncedAtUtc?: string | null;
}

// A playlist carries song ids, joined against the /songs list like an album's trackIds.
export interface LibraryPlaylist {
  id: number;
  name: string;
  source: PlaylistSource | null;
  // What plays, in order: the synced tracks, then the ones added in MusicHoarder.
  songIds: number[];
  // The songs added in MusicHoarder — the only ones that can be removed or reordered here.
  addedSongIds: number[];
  // Synced tracks not in the library yet.
  missingCount: number;
  exportToLibrary: boolean;
  exportedAtUtc?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface PlaylistsResponse {
  playlists: LibraryPlaylist[];
  // Whether this account's playlists can be written into the library (the library owner's only).
  canExport: boolean;
}

export interface PlaylistSongsResult {
  added: number;
  alreadyPresent: number;
  playlist: LibraryPlaylist;
}

export type PlaylistImportMatchReason = 'path' | 'filename' | 'metadata';

export interface PlaylistImportMatchedTrack {
  songId: number;
  title: string;
  artist: string;
  album?: string | null;
  durationSeconds?: number | null;
  matchReason: PlaylistImportMatchReason;
  sourceIndex: number;
}

export interface PlaylistImportUnmatchedEntry {
  sourceIndex: number;
  displayText: string;
  rawLocation: string;
}

export interface PlaylistImportPreview {
  suggestedName: string;
  fileName: string;
  totalEntries: number;
  duplicateCount: number;
  matched: PlaylistImportMatchedTrack[];
  unmatched: PlaylistImportUnmatchedEntry[];
}

export async function fetchPlaylists(): Promise<PlaylistsResponse> {
  return requestJson<PlaylistsResponse>('/api/playlists');
}

export async function createPlaylist(
  name: string,
  songIds: number[] = []
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>('/api/playlists', {
    method: 'POST',
    body: JSON.stringify({ name, songIds })
  });
}

export async function previewPlaylistImport(file: File): Promise<PlaylistImportPreview> {
  const form = new FormData();
  form.append('file', file, file.name);
  return requestJson<PlaylistImportPreview>('/api/playlists/import/preview', {
    method: 'POST',
    body: form
  });
}

export async function importPlaylist(name: string, songIds: number[]): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>('/api/playlists/import', {
    method: 'POST',
    body: JSON.stringify({ name, songIds })
  });
}

export async function updatePlaylist(
  id: number,
  patch: { name?: string; exportToLibrary?: boolean }
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}`, {
    method: 'PATCH',
    body: JSON.stringify(patch)
  });
}

export async function deletePlaylist(id: number): Promise<{ message: string }> {
  return requestJson(`/api/playlists/${id}`, { method: 'DELETE' });
}

export async function addPlaylistSongs(
  id: number,
  songIds: number[]
): Promise<PlaylistSongsResult> {
  return requestJson<PlaylistSongsResult>(`/api/playlists/${id}/songs`, {
    method: 'POST',
    body: JSON.stringify({ songIds })
  });
}

export async function reorderPlaylistSongs(
  id: number,
  songIds: number[]
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/songs`, {
    method: 'PUT',
    body: JSON.stringify({ songIds })
  });
}

export async function removePlaylistSong(id: number, songId: number): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/songs/${songId}`, { method: 'DELETE' });
}

// ---------------------------------------------------------------------------
// Auth API
// ---------------------------------------------------------------------------

export type AuthRole = 'Admin' | 'Demo' | 'Member';

export interface AuthMe {
  id: string;
  email: string;
  role: AuthRole;
  displayName: string | null;
  hasPassword?: boolean;
  emailDeliveryConfigured?: boolean;
}

export async function fetchCurrentUser(): Promise<AuthMe | null> {
  const response = await fetch(`${API_PREFIX}/api/auth/me`, { cache: 'no-store' });
  if (response.status === 401) return null;
  await throwIfFailed('/api/auth/me', response);
  return (await response.json()) as AuthMe;
}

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

export interface SettingsPathsView {
  sourceDirectory: string;
  destinationDirectory: string;
  fpcalcPath: string;
}

export interface SettingsProvidersView {
  acoustId: boolean;
  musicBrainzWeb: boolean;
  spotifyApi: boolean;
  tracker: boolean;
  deezer: boolean;
  appleMusic: boolean;
}

export interface SettingsSpotifyView {
  oAuthRedirectBaseUrl: string;
  scopes: string[];
}

export interface SettingsQualityGradingView {
  enabled: boolean;
  configured: boolean;
}

export interface SettingsLyricsTranscriptionView {
  /** True when a transcription provider is configured on the server (the experimental feature is live). */
  enabled: boolean;
  /** Runtime toggle: the background sweep gives songs with no LRC AI-timed lyrics. */
  autoSync?: boolean;
  /** False until someone decides about {@link autoSync}; the app asks the admin once while it is. */
  autoSyncChosen?: boolean;
}

export interface SettingsLyricsTranslationView {
  /** True when the OpenRouter creds (QualityGrading) + a translation model are configured on the server. */
  enabled: boolean;
}

export interface SettingsDownloadsView {
  /** Deploy-time feature switch: wishlist downloads available at all (yt-dlp + a writable download dir). */
  enabled: boolean;
  /** Runtime toggle: auto-sweep Pending wishlist items in the background. Flippable from the UI. */
  autoDownload: boolean;
  /**
   * Runtime toggle: queue the missing tracks of albums you already own part of. Rides the same
   * downloader, so it only means anything when {@link enabled} is true.
   */
  albumCompletion: boolean;
  /**
   * Runtime toggle: once a download's library copy is verified, delete the staged copy so downloads
   * stop being stored twice. Only means anything when {@link enabled} is true.
   */
  releaseStagedSources: boolean;
  /**
   * Runtime toggle: download a song's music video by itself when it is confident it is the song's own
   * moving clip (right artist, title and length). Absent from a server that predates the setting.
   */
  autoDownloadMusicVideos?: boolean;
}

export interface SettingsResponse {
  paths: SettingsPathsView;
  providers: SettingsProvidersView;
  spotify: SettingsSpotifyView;
  qualityGrading: SettingsQualityGradingView;
  lyricsTranscription: SettingsLyricsTranscriptionView;
  lyricsTranslation?: SettingsLyricsTranslationView;
  downloads: SettingsDownloadsView;
  updatedAtUtc: string | null;
}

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

export async function fetchSettings(): Promise<SettingsResponse> {
  return requestJson<SettingsResponse>('/api/settings');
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

/** How many suggestions the Inbox's two name queues hold. */
export interface InboxNameCounts {
  /** Artist names: variant-spelling clusters plus combined credits. */
  artists: number;
  /** Album names: split albums plus duplicate-name pairs. */
  albums: number;
}

/**
 * The Artist names and Album names counts, without their reports. For the shell's badges, which
 * show two numbers on every page: each of the three reports behind them makes the server walk the
 * whole library, and this counts all three from one walk.
 */
export async function fetchInboxNameCounts(): Promise<InboxNameCounts> {
  return requestJson<InboxNameCounts>('/api/inbox/name-counts');
}

/** How many items the Inbox's two server-counted decision queues hold. */
export interface InboxDecisionCounts {
  /** Duplicate tracks: active duplicate groups. */
  dupes: number;
  /** AI flagged: latest grades with Wrong or Questionable verdict. */
  ai: number;
}

/**
 * The Duplicate tracks and AI flagged counts, without loading the duplicate report or quality
 * overview. Used by the shell's nav badges on every page load.
 */
export async function fetchInboxDecisionCounts(): Promise<InboxDecisionCounts> {
  return requestJson<InboxDecisionCounts>('/api/inbox/decision-counts');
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

export interface QualityProgress {
  active: boolean;
  aiGradingConfigured?: boolean;
  aiGradingEnabled?: boolean;
  lastError?: { code: string; message: string; atUtc: string } | null;
  runId?: string;
  total?: number;
  processed?: number;
  graded?: number;
  skipped?: number;
  failed?: number;
  isComplete?: boolean;
  startedAt?: string;
  completedAt?: string | null;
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

export async function fetchQualityProgress(signal?: AbortSignal): Promise<QualityProgress> {
  return requestJson<QualityProgress>('/api/quality/progress', { signal });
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
