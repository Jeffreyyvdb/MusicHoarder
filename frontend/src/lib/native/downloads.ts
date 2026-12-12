/**
 * The page's side of the music kept on the phone (`Downloads` plugin, `mobile/plugin`). One protocol
 * with the native side (`DownloadsPlugin.swift`) and with the app's bundled offline page
 * (`mobile/www/offline.js`): add methods and fields, never rename or remove.
 *
 * Only asking for downloads happens here. Playing one needs nothing from the page: the device's
 * player looks a track's stream address up among the files it has, and plays the file.
 *
 * A browser, Android and an iOS build from before this have no such plugin: {@link downloadsPlugin}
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
}

export interface DownloadCollection {
  id: string;
  title: string;
  subtitle: string;
  artwork: string | null;
}

export type DownloadState = 'waiting' | 'ready' | 'failed';
const FAILURES = ['space', 'auth', 'gone', 'server', 'network'] as const;
export type DownloadFailure = (typeof FAILURES)[number];

export interface DownloadLibrary {
  songs: ReadonlyMap<number, { state: DownloadState; failure: DownloadFailure | null }>;
  collections: readonly { id: string; title: string; songIds: readonly number[] }[];
  bytes: number;
  /** Songs are waiting, and the phone is on mobile data, which downloads never use. */
  waitsForWifi: boolean;
}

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

/**
 * Switch the web view to the app's bundled offline Downloads view. Returns false without calling
 * the plugin on builds that lack `openOffline` (Capacitor hangs forever on unknown methods).
 */
export async function openOfflineDownloads(): Promise<boolean> {
  if (!canOpenOfflineDownloads()) return false;
  await downloadsPlugin()?.call('openOffline');
  return true;
}

/** Whether at least one downloaded song is ready to play offline. */
export function hasReadyDownload(library: DownloadLibrary): boolean {
  for (const song of library.songs.values()) {
    if (song.state === 'ready') return true;
  }
  return false;
}

/** Whether the in-app offline banner offering "Open Downloads" should be shown. */
export function shouldShowOfflineDownloadsBanner(state: {
  offline: boolean;
  available: boolean;
  canOpenOffline: boolean;
  library: DownloadLibrary;
}): boolean {
  return (
    state.offline && state.available && state.canOpenOffline && hasReadyDownload(state.library)
  );
}

function list(value: unknown): Record<string, unknown>[] {
  return Array.isArray(value)
    ? value.filter((item): item is Record<string, unknown> => typeof item === 'object' && !!item)
    : [];
}

/** The boundary: what the app answers is read field by field, never trusted as a shape. */
export function parseDownloads(raw: unknown): DownloadLibrary {
  const { songs, collections, bytes, waitsForWifi } = (raw ?? {}) as Record<string, unknown>;
  const byId = new Map<number, { state: DownloadState; failure: DownloadFailure | null }>();
  for (const { id, state, failure } of list(songs)) {
    if (typeof id !== 'number') continue;
    byId.set(id, {
      state: state === 'ready' || state === 'failed' ? state : 'waiting',
      failure: FAILURES.find((known) => known === failure) ?? null
    });
  }
  return {
    songs: byId,
    collections: list(collections).flatMap(({ id, title, songIds }) =>
      typeof id === 'string'
        ? [
            {
              id,
              title: typeof title === 'string' ? title : '',
              songIds: Array.isArray(songIds)
                ? songIds.filter((each): each is number => typeof each === 'number')
                : []
            }
          ]
        : []
    ),
    bytes: typeof bytes === 'number' && bytes > 0 ? bytes : 0,
    waitsForWifi: waitsForWifi === true
  };
}
