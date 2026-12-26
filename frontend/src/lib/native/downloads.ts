/**
 * The page's side of the music kept on the phone (`Downloads` plugin, `mobile/plugin`). One protocol
 * with the native side (`DownloadsPlugin.swift`, `DownloadsPlugin.java`) and with the app's bundled offline page
 * (`mobile/www/offline.js`): add methods and fields, never rename or remove.
 *
 * Only asking for downloads happens here. Playing one needs nothing from the page: the device's
 * player looks a track's stream address up among the files it has, and plays the file.
 *
 * Browsers and app builds from before the plugin have none: {@link downloadsPlugin}
 * is null there, and nothing offers a download.
 */

import { hasMethod, nativePlugin, type NativePlugin } from './shell.ts';

/** A song to keep. `url` is the address the player streams it from: how the player finds the file. */
export interface DownloadRequest {
  id: number;
  url: string;
  title: string;
  artist: string;
  album: string;
  artwork: string | null;
  duration: number | null;
  /** What the file holds ("flac"): iOS goes by it. */
  extension: string;
  /** Where to fetch a smaller version of the song from, when it is not kept as `url` streams it. */
  source?: string;
}

export interface DownloadCollection {
  id: string;
  title: string;
  subtitle: string;
  artwork: string | null;
}

export type DownloadState = 'waiting' | 'ready' | 'failed';
const FAILURES = ['space', 'device', 'auth', 'gone', 'server', 'network'] as const;
export type DownloadFailure = (typeof FAILURES)[number];

/** Synthetic collection id where songs downloaded one by one are kept together. */
export const PICKED_COLLECTION_ID = 'songs';
/** Collection id used when downloading Favourites. */
export const FAVOURITES_COLLECTION_ID = 'favourites';

export interface DownloadLibrarySong {
  state: DownloadState;
  failure: DownloadFailure | null;
  /** Stored file size in bytes when reported by the native plugin (`null` on older iOS builds). */
  bytes: number | null;
  title: string;
  artist: string;
  album: string;
}

export interface DownloadLibraryCollection {
  id: string;
  title: string;
  subtitle: string;
  songIds: readonly number[];
}

export interface DownloadLibrary {
  songs: ReadonlyMap<number, DownloadLibrarySong>;
  collections: readonly DownloadLibraryCollection[];
  bytes: number;
  /** Songs are waiting, and the phone is on mobile data while cellular downloads are disabled. */
  waitsForWifi: boolean;
  /** Whether the phone is currently on a metered/cellular connection, when reported by native. */
  metered?: boolean;
  /** Monotonic version counter from the native store, when reported. */
  version?: number;
}

export interface DownloadDelta {
  version: number;
  baseVersion: number;
  fullSync: boolean;
  bytes: number;
  waitsForWifi: boolean;
  metered?: boolean;
  songs: ReadonlyMap<number, DownloadLibrarySong>;
  removedSongIds: readonly number[];
  collections: readonly DownloadLibraryCollection[] | null;
}

export interface DownloadPolicy {
  allowCellular: boolean;
  /** Maximum bytes to retain in the offline download store, or null for unlimited. */
  storageCapBytes: number | null;
}

export const DEFAULT_DOWNLOAD_POLICY: DownloadPolicy = {
  allowCellular: false,
  storageCapBytes: null
};

const GIB = 1024 ** 3;

export const STORAGE_CAP_OPTIONS: readonly { label: string; bytes: number | null }[] = [
  { label: '2 GB', bytes: 2 * GIB },
  { label: '5 GB', bytes: 5 * GIB },
  { label: '10 GB', bytes: 10 * GIB },
  { label: 'Unlimited', bytes: null }
];

export const EMPTY_DOWNLOADS: DownloadLibrary = {
  songs: new Map(),
  collections: [],
  bytes: 0,
  waitsForWifi: false
};

export function downloadsPlugin(): NativePlugin | null {
  return nativePlugin('Downloads');
}

/**
 * Whether this build's `Downloads` plugin supports `openOffline`, which loads the bundled offline
 * Downloads view without stopping playback.
 */
export function canOpenOfflineDownloads(): boolean {
  return hasMethod('Downloads', 'openOffline');
}

/** Whether this build's `Downloads` plugin supports `retryFailed`; an older one never answers it. */
export function canRetryFailedDownloads(): boolean {
  return hasMethod('Downloads', 'retryFailed');
}

/** Whether this build's `Downloads` plugin supports reading/updating cellular & storage cap policy. */
export function canSetDownloadPolicy(): boolean {
  return hasMethod('Downloads', 'setPolicy');
}

export function parseDownloadPolicy(raw: unknown): DownloadPolicy {
  const { allowCellular, storageCapBytes } = (raw ?? {}) as Record<string, unknown>;
  const cap =
    typeof storageCapBytes === 'number' && Number.isFinite(storageCapBytes) && storageCapBytes > 0
      ? Math.floor(storageCapBytes)
      : null;
  return {
    allowCellular: allowCellular === true,
    storageCapBytes: cap
  };
}

/** Reads the persisted download policy from native, defaulting safely on older builds. */
export async function getDownloadPolicy(): Promise<DownloadPolicy> {
  if (!hasMethod('Downloads', 'policy')) return { ...DEFAULT_DOWNLOAD_POLICY };
  const answer = await downloadsPlugin()
    ?.call('policy')
    .catch(() => null);
  return parseDownloadPolicy(answer);
}

/** Updates the persisted download policy on native; returns null on builds without `setPolicy`. */
export async function setDownloadPolicy(
  patch: Partial<DownloadPolicy>
): Promise<DownloadPolicy | null> {
  if (!canSetDownloadPolicy()) return null;
  const payload: Record<string, unknown> = {};
  if (patch.allowCellular !== undefined) payload.allowCellular = patch.allowCellular;
  if (patch.storageCapBytes !== undefined) {
    payload.storageCapBytes = patch.storageCapBytes ?? 0;
  }
  const answer = await downloadsPlugin()?.call('setPolicy', payload);
  return parseDownloadPolicy(answer);
}

export interface DeviceStorage {
  /** The room left on the phone in bytes, or null when the app does not say. */
  freeBytes: number | null;
  /** This app build can keep a compressed version of a song (`DownloadRequest.source`). */
  compressed: boolean;
}

/** What the phone can take. A build from before `storage` says nothing. */
export async function deviceStorage(): Promise<DeviceStorage> {
  if (!hasMethod('Downloads', 'storage')) return { freeBytes: null, compressed: false };
  const answer = await downloadsPlugin()
    ?.call('storage')
    .catch(() => null);
  const { freeBytes, compressed } = (answer ?? {}) as Record<string, unknown>;
  return {
    freeBytes: typeof freeBytes === 'number' && freeBytes >= 0 ? freeBytes : null,
    compressed: compressed === true
  };
}

/**
 * Switch the web view to the app's bundled offline Downloads view. Returns false without calling
 * the plugin on builds that lack `openOffline` (Capacitor hangs forever on unknown methods).
 */
export async function openOfflineDownloads(): Promise<boolean> {
  if (!canOpenOfflineDownloads()) return false;
  await downloadsPlugin()?.call('openOffline');
  return true;
}

function list(value: unknown): Record<string, unknown>[] {
  return Array.isArray(value)
    ? value.filter((item): item is Record<string, unknown> => typeof item === 'object' && !!item)
    : [];
}

function parseSongs(rawSongs: unknown): Map<number, DownloadLibrarySong> {
  const byId = new Map<number, DownloadLibrarySong>();
  for (const { id, state, failure, bytes: songBytes, title, artist, album } of list(rawSongs)) {
    if (typeof id !== 'number') continue;
    byId.set(id, {
      state: state === 'ready' || state === 'failed' ? state : 'waiting',
      failure: FAILURES.find((known) => known === failure) ?? null,
      bytes:
        typeof songBytes === 'number' && Number.isFinite(songBytes) && songBytes >= 0
          ? songBytes
          : null,
      title: typeof title === 'string' ? title : '',
      artist: typeof artist === 'string' ? artist : '',
      album: typeof album === 'string' ? album : ''
    });
  }
  return byId;
}

function parseCollections(rawCollections: unknown): DownloadLibraryCollection[] {
  return list(rawCollections).flatMap(({ id, title, subtitle, songIds }) =>
    typeof id === 'string'
      ? [
          {
            id,
            title: typeof title === 'string' ? title : '',
            subtitle: typeof subtitle === 'string' ? subtitle : '',
            songIds: Array.isArray(songIds)
              ? songIds.filter((each): each is number => typeof each === 'number')
              : []
          }
        ]
      : []
  );
}

function parseVersion(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isInteger(value) && value >= 0 ? value : undefined;
}

/** The boundary: what the app answers is read field by field, never trusted as a shape. */
export function parseDownloads(raw: unknown): DownloadLibrary {
  const { songs, collections, bytes, waitsForWifi, metered, version } = (raw ?? {}) as Record<
    string,
    unknown
  >;
  const parsedVersion = parseVersion(version);
  return {
    songs: parseSongs(songs),
    collections: parseCollections(collections),
    bytes: typeof bytes === 'number' && bytes > 0 ? bytes : 0,
    waitsForWifi: waitsForWifi === true,
    ...(typeof metered === 'boolean' ? { metered } : {}),
    ...(parsedVersion !== undefined ? { version: parsedVersion } : {})
  };
}

/**
 * Parses a coalesced `"changed"` event payload. Returns `null` for empty `{}` payloads from older
 * iOS builds or malformed events so the store falls back to `library()`.
 */
export function parseDownloadDelta(raw: unknown): DownloadDelta | null {
  if (!raw || typeof raw !== 'object') return null;
  const {
    version,
    baseVersion,
    fullSync,
    bytes,
    waitsForWifi,
    metered,
    songs,
    removedSongIds,
    collections
  } = raw as Record<string, unknown>;
  const parsedVersion = parseVersion(version);
  const parsedBaseVersion = parseVersion(baseVersion);
  if (parsedVersion === undefined || parsedBaseVersion === undefined) return null;
  return {
    version: parsedVersion,
    baseVersion: parsedBaseVersion,
    fullSync: fullSync === true,
    bytes: typeof bytes === 'number' && bytes > 0 ? bytes : 0,
    waitsForWifi: waitsForWifi === true,
    ...(typeof metered === 'boolean' ? { metered } : {}),
    songs: parseSongs(songs),
    removedSongIds: Array.isArray(removedSongIds)
      ? removedSongIds.filter((id): id is number => typeof id === 'number')
      : [],
    collections: Array.isArray(collections) ? parseCollections(collections) : null
  };
}
