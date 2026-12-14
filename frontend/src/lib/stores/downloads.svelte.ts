/**
 * The music kept on this phone, as the app shell reports it. The device owns the list and does the
 * fetching, with this page open or not; this mirrors it and passes on what the user asks for. Empty
 * and `available === false` everywhere but in an iPhone app that has the `Downloads` plugin.
 */

import { coverThumbUrl, toPlayerSong, type ApiSong } from '#lib/api-client.ts';
import { formatOf } from '#lib/audio-formats.ts';
import {
  canRetryFailedDownloads,
  downloadsPlugin,
  EMPTY_DOWNLOADS,
  FAVOURITES_COLLECTION_ID,
  parseDownloads,
  PICKED_COLLECTION_ID,
  type DownloadCollection,
  type DownloadLibrary,
  type DownloadRequest,
  type DownloadState
} from '#lib/native/downloads.ts';
import { playerStore } from '#lib/stores/player.svelte.ts';

export { FAVOURITES_COLLECTION_ID, PICKED_COLLECTION_ID };

export type DownloadStatus =
  | { kind: 'none' }
  /** Some songs are on their way. */
  | { kind: 'working'; ready: number; total: number }
  /** Nothing is on its way, and some songs are not here: failed, or added to the list since. */
  | { kind: 'partial'; ready: number; total: number }
  | { kind: 'ready' };

/** Where songs downloaded one by one are kept together. */
const PICKED: DownloadCollection = {
  id: PICKED_COLLECTION_ID,
  title: 'Songs',
  subtitle: '',
  artwork: null
};

/** 16-bit stereo at 48 kHz, which is what the server converts to. */
const WAV_BYTES_PER_SECOND = 192_000;

let library = $state.raw<DownloadLibrary>(EMPTY_DOWNLOADS);
let account: string | null = null;
let listening = false;

async function ask(method: string, options?: Record<string, unknown>): Promise<void> {
  const plugin = downloadsPlugin();
  if (plugin) library = parseDownloads(await plugin.call(method, options));
}

function request(song: ApiSong, fallbackArtist: string): DownloadRequest {
  const playable = toPlayerSong(song, fallbackArtist);
  const { url, converted } = playerStore.sourceFor(playable);
  const absolute = (path: string) => new URL(path, location.href).href;
  const cover = coverThumbUrl(playable.coverUrl, 512);
  return {
    id: song.id,
    url: absolute(url),
    title: playable.title,
    artist: playable.artist,
    album: playable.album ?? '',
    artwork: cover ? absolute(cover) : null,
    duration: song.durationSeconds ?? null,
    extension: converted ? 'wav' : (formatOf(song.extension) ?? '')
  };
}

const fallbackArtistOf = (song: ApiSong) => song.albumArtist?.trim() || 'Unknown Artist';

export const downloadsStore = {
  /** Not reactive: the plugin is there from the page's first script or not at all. */
  get available(): boolean {
    return downloadsPlugin() !== null;
  },
  get library(): DownloadLibrary {
    return library;
  },

  /**
   * This account is signed in: show its downloads, and go on with the unfinished ones.
   * Pass `{ force: true }` to refresh native cookies and retry `.auth` failures even when
   * this account is already open.
   */
  async open(userId: string, options?: { force?: boolean }): Promise<void> {
    const plugin = downloadsPlugin();
    if (!plugin || (!options?.force && account === userId)) return;
    account = userId;
    if (!listening) {
      listening = true;
      plugin.listen('changed', () => void ask('library').catch(() => {}));
    }
    try {
      await ask('open', { owner: `${location.origin}|${userId}` });
    } catch (err) {
      account = null;
      if (options?.force) throw err;
    }
  },

  /** Where this song's download stands, or null when it was never asked for. */
  stateOf(songId: number): DownloadState | null {
    return library.songs.get(songId)?.state ?? null;
  },

  /** About how much room these songs take. A converted one is stored as WAV, whatever it was. */
  sizeOf(songs: readonly ApiSong[]): number {
    let bytes = 0;
    for (const song of songs) {
      const { converted } = playerStore.sourceFor(toPlayerSong(song, fallbackArtistOf(song)));
      bytes += converted ? (song.durationSeconds ?? 0) * WAV_BYTES_PER_SECOND : song.fileSizeBytes;
    }
    return bytes;
  },

  /** How much of the list behind `collectionId`, as it is now, is on the phone. */
  statusOf(collectionId: string, songs: readonly ApiSong[]): DownloadStatus {
    const kept = library.collections.find((collection) => collection.id === collectionId);
    if (!kept) return { kind: 'none' };
    const named = new Set(kept.songIds);
    let ready = 0;
    let waiting = 0;
    for (const { id } of songs) {
      const state = named.has(id) ? library.songs.get(id)?.state : undefined;
      if (state === 'ready') ready += 1;
      else if (state === 'waiting') waiting += 1;
    }
    const total = songs.length;
    if (waiting > 0) return { kind: 'working', ready, total };
    return ready === total ? { kind: 'ready' } : { kind: 'partial', ready, total };
  },

  /** Keep exactly these songs as `collection`. Again for a changed list, or to retry. */
  keep(collection: DownloadCollection, songs: readonly ApiSong[]): Promise<void> {
    const artwork = coverThumbUrl(collection.artwork, 512);
    return ask('keep', {
      collection: {
        ...collection,
        artwork: artwork ? new URL(artwork, location.href).href : null
      },
      songs: songs.map((song) => request(song, fallbackArtistOf(song)))
    });
  },

  keepSong(song: ApiSong): Promise<void> {
    return ask('keep', {
      collection: { ...PICKED },
      songs: [request(song, fallbackArtistOf(song))],
      append: true
    });
  },

  remove: (collectionId: string) => ask('removeCollection', { id: collectionId }),
  /** Takes the song out of every list it was downloaded with. */
  removeSong: (songId: number) => ask('removeSong', { id: songId }),
  removeAll: () => ask('removeAll'),
  /** False on an app build from before `retryFailed`. */
  get canRetryFailed(): boolean {
    return canRetryFailedDownloads();
  },

  /** Moves every failed song back to waiting so the device fetches them again. */
  retryFailed: () => ask('retryFailed'),

  /** The account left this phone, and its music with it. */
  async forget(): Promise<void> {
    await ask('removeAll').catch(() => {});
    library = EMPTY_DOWNLOADS;
    account = null;
  }
};
