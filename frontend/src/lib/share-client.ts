// Client for the anonymous share surface (/api/share/{token}) consumed by the public
// /share/[token] page. Kept separate from api-client.ts: these calls carry no session and
// must work for visitors without an account. All requests still go through the same-origin
// /api/mh proxy, so no CORS is involved.

import type { LyricsProvenance } from '#lib/types.ts';

const API_PREFIX = '/api/mh';

export interface ShareTrack {
  id: number;
  title: string;
  artist?: string | null;
  trackNumber?: number | null;
  discNumber?: number | null;
  durationMs?: number | null;
  extension?: string | null;
  bitRate?: number | null;
  hasCoverArt: boolean;
  hasSyncedLyrics: boolean;
  hasPlainLyrics: boolean;
  isInstrumental: boolean;
  /** A Ready music video rides along on the share; played muted behind the page. */
  hasVideo: boolean;
  /** Owner-curated sync: videoTime = audioTime + videoOffsetMs / 1000. */
  videoOffsetMs?: number | null;
  videoDurationSeconds?: number | null;
  /** The bars baked into the video's frame, which the backdrop crops (see SongVideoInfo). */
  videoLetterbox?: number | null;
  videoPillarbox?: number | null;
}

export interface SharePayload {
  scope: 'Song' | 'Album' | 'Playlist';
  sharedSongId?: number | null;
  /** Presentation skin active when the owner shared the link (e.g. `'hardware'` for SPEC-01). */
  skin?: string | null;
  album: { title?: string | null; artist?: string | null; year?: number | null };
  playlist?: { title: string } | null;
  tracks: ShareTrack[];
}

export interface ShareLyrics {
  id: number;
  synced?: string | null;
  plain?: string | null;
  isInstrumental: boolean;
  /**
   * How much of these lyrics came from an AI. The share page is read by people who never see the
   * library UI, so the disclosure has to travel with the words rather than live in the app.
   */
  lyricsProvenance?: LyricsProvenance | null;
  /** LLM pronunciation guide + English translation — present only when fresh (never stale docs). */
  romanizedSynced?: string | null;
  romanizedPlain?: string | null;
  translatedSynced?: string | null;
  translatedPlain?: string | null;
  detectedLanguage?: string | null;
}

export type ShareLoadErrorKind = 'not_found' | 'transient';

export class ShareLoadError extends Error {
  readonly kind: ShareLoadErrorKind;
  readonly status: number | null;

  constructor(kind: ShareLoadErrorKind, message: string, status: number | null = null) {
    super(message);
    this.name = 'ShareLoadError';
    this.kind = kind;
    this.status = status;
  }
}

export function classifyShareLoadError(error: unknown): ShareLoadErrorKind {
  if (error instanceof ShareLoadError) return error.kind;
  const status =
    typeof error === 'object' &&
    error !== null &&
    'status' in error &&
    typeof error.status === 'number'
      ? error.status
      : null;
  if (status === 404 || status === 410) return 'not_found';
  return 'transient';
}

/**
 * Load a share's playable tracklist + display metadata. Takes the caller's `fetch` so the
 * page load works during SSR (SvelteKit resolves the relative proxy route internally).
 */
export async function fetchSharePayload(
  fetchFn: typeof fetch,
  token: string
): Promise<SharePayload> {
  let response: Response;
  try {
    response = await fetchFn(`${API_PREFIX}/api/share/${encodeURIComponent(token)}`, {
      cache: 'no-store'
    });
  } catch {
    throw new ShareLoadError(
      'transient',
      'Could not reach MusicHoarder right now. Check your connection and try again.'
    );
  }
  if (!response.ok) {
    if (response.status === 404 || response.status === 410) {
      throw new ShareLoadError(
        'not_found',
        'This share link does not exist or has been revoked.',
        response.status
      );
    }
    throw new ShareLoadError(
      'transient',
      `Could not load this share link (${response.status}).`,
      response.status
    );
  }
  return (await response.json()) as SharePayload;
}

export async function fetchShareLyrics(token: string, songId: number): Promise<ShareLyrics> {
  const response = await fetch(shareApiUrl(token, songId, 'lyrics'), { cache: 'no-store' });
  if (!response.ok) throw new Error(`Could not load lyrics (${response.status}).`);
  return (await response.json()) as ShareLyrics;
}

export function shareStreamUrl(token: string, songId: number): string {
  return shareApiUrl(token, songId, 'stream');
}

export function shareVideoStreamUrl(token: string, songId: number): string {
  return shareApiUrl(token, songId, 'video/stream');
}

export function shareCoverUrl(token: string, songId: number, size?: number): string {
  const base = shareApiUrl(token, songId, 'cover');
  return size ? `${base}?size=${Math.round(size)}` : base;
}

function shareApiUrl(token: string, songId: number, leaf: string): string {
  return `${API_PREFIX}/api/share/${encodeURIComponent(token)}/songs/${songId}/${leaf}`;
}

// ── Open/play beacons (counted on the owner's Share links page) ──────────────────────────────

/**
 * The referrer worth reporting: another site's (TikTok, a chat app, `android-app://…` from Chrome
 * on Android), never this origin's own — a reload or an in-app hop says nothing about where the
 * visitor came from.
 */
export function externalReferrer(referrer: string, origin: string): string | null {
  if (!referrer) return null;
  try {
    return new URL(referrer).origin === origin ? null : referrer;
  } catch {
    return null;
  }
}

/**
 * Tell the server this page was opened; resolves once it has answered (never rejects). For a visitor
 * signed in to this instance, that open also files the link in their chat with its owner. A script beacon rather than a count in the
 * payload load, because link-preview crawlers fetch the server-rendered page for its og-tags and run
 * no script. `keepalive` lets it finish if the visitor leaves at once. Failures are nobody's concern.
 */
export function reportShareVisit(token: string, referrer: string | null): Promise<void> {
  return fetch(`${API_PREFIX}/api/share/${encodeURIComponent(token)}/visit`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ referrer }),
    keepalive: true,
    cache: 'no-store'
  }).then(
    () => {},
    () => {}
  );
}

/** Fire-and-forget: a shared track started playing. */
export function reportSharePlay(token: string, songId: number): void {
  void fetch(shareApiUrl(token, songId, 'play'), {
    method: 'POST',
    keepalive: true,
    cache: 'no-store'
  }).catch(() => {});
}

/** The conversation a share link you opened was put in, and who shared it; null when there is none. */
export async function fetchChatShareContext(
  token: string
): Promise<{ conversationId: string; ownerName: string } | null> {
  try {
    const response = await fetch(
      `${API_PREFIX}/api/chat/share-links/${encodeURIComponent(token)}`,
      { cache: 'no-store' }
    );
    if (!response.ok) return null;
    return (await response.json()) as { conversationId: string; ownerName: string };
  } catch {
    return null;
  }
}

// ── Umami events (named, in the self-hosted analytics; see $lib/analytics/umami) ─────────────

/** Umami caps event-data strings at 500 characters. */
const UMAMI_TEXT_MAX = 500;

function eventData(fields: Record<string, string | null | undefined>): Record<string, string> {
  const out: Record<string, string> = {};
  for (const [key, value] of Object.entries(fields)) {
    const text = value?.trim();
    if (text) out[key] = text.slice(0, UMAMI_TEXT_MAX);
  }
  return out;
}

/**
 * `share-open`'s properties: what the link shares, by name — the page-view Umami records on its
 * own only carries the link's opaque token in its URL.
 */
export function shareOpenEventData(payload: SharePayload): Record<string, string> {
  const shared = payload.tracks.find((t) => t.id === payload.sharedSongId) ?? payload.tracks[0];
  if (payload.scope === 'Playlist') {
    return eventData({
      scope: 'playlist',
      title: payload.playlist?.title ?? shared?.title
    });
  }
  const isAlbum = payload.scope === 'Album';
  return eventData({
    scope: isAlbum ? 'album' : 'song',
    title: isAlbum ? (payload.album.title ?? shared?.title) : shared?.title,
    artist: isAlbum
      ? (payload.album.artist ?? shared?.artist)
      : (shared?.artist ?? payload.album.artist)
  });
}

/** `share-play`'s properties: the track that started, and the album/playlist when the link shares one. */
export function sharePlayEventData(
  payload: SharePayload,
  track: ShareTrack
): Record<string, string> {
  if (payload.scope === 'Playlist') {
    return eventData({
      scope: 'playlist',
      title: track.title,
      artist: track.artist,
      playlist: payload.playlist?.title
    });
  }
  const isAlbum = payload.scope === 'Album';
  return eventData({
    scope: isAlbum ? 'album' : 'song',
    title: track.title,
    artist: track.artist ?? payload.album.artist,
    album: isAlbum ? payload.album.title : null
  });
}
