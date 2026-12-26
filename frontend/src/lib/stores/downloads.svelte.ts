/**
 * The music kept on this phone, as the app shell reports it. The device owns the list and does the
 * fetching, with this page open or not; this mirrors it and passes on what the user asks for. Empty
 * and `available === false` everywhere but in an iPhone app that has the `Downloads` plugin.
 */

import { createSubscriber } from 'svelte/reactivity';
import { coverThumbUrl, toPlayerSong } from '#lib/media-urls.ts';
import type { ApiSong } from '#lib/api/songs.ts';
import { formatOf, transcodedStreamUrl } from '#lib/audio-formats.ts';
import { DOWNLOAD_QUALITY_STORAGE_KEY, readDownloadQuality } from '#lib/download-quality.ts';
import {
  canRetryFailedDownloads,
  canSetDownloadPolicy,
  DEFAULT_DOWNLOAD_POLICY,
  deviceStorage,
  downloadsPlugin,
  EMPTY_DOWNLOADS,
  getDownloadPolicy,
  parseDownloadDelta,
  parseDownloads,
  PICKED_COLLECTION_ID,
  setDownloadPolicy,
  type DownloadCollection,
  type DownloadDelta,
  type DownloadLibrary,
  type DownloadLibrarySong,
  type DownloadPolicy,
  type DownloadRequest,
  type DownloadState
} from '#lib/native/downloads.ts';
import { forgetPhoneAccount, rememberPhoneAccount } from '#lib/native/phone-accounts.ts';
import { hasMethod } from '#lib/native/shell.ts';
import type { StreamQuality } from '#lib/playback-quality.ts';
import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';

export { PICKED_COLLECTION_ID };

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

const EMPTY_COLLECTION_IDS: ReadonlySet<string> = new Set();
const EMPTY_SONG_IDS: ReadonlySet<number> = new Set();
const EMPTY_READY_PICKED: readonly number[] = [];

/**
 * Per-song reactive slot following the pattern in `viewport-fill.svelte.ts`: reading `stateOf(id)`
 * subscribes only to that song's signal instead of the full `library` snapshot.
 */
class SongStateSlot {
  #state: DownloadState | null;
  #update: (() => void) | undefined;
  #subscribe: () => void;

  constructor(initial: DownloadState | null, onUnsubscribe: () => void) {
    this.#state = initial;
    this.#subscribe = createSubscriber((update) => {
      this.#update = update;
      return () => {
        this.#update = undefined;
        onUnsubscribe();
      };
    });
  }

  get value(): DownloadState | null {
    this.#subscribe();
    return this.#state;
  }

  peek(): DownloadState | null {
    return this.#state;
  }

  set(next: DownloadState | null): void {
    if (this.#state === next) return;
    this.#state = next;
    this.#update?.();
  }
}

let songsMap = new Map<number, DownloadLibrarySong>();
let library = $state.raw<DownloadLibrary>(EMPTY_DOWNLOADS);
let downloadedCollectionIds = $state.raw<ReadonlySet<string>>(EMPTY_COLLECTION_IDS);
let downloadedSongIds = $state.raw<ReadonlySet<number>>(EMPTY_SONG_IDS);
let readyPickedSongIds = $state.raw<readonly number[]>(EMPTY_READY_PICKED);
let hasReady = $state(false);
let waitsForWifi = $state(false);
let metered = $state(false);
let policy = $state.raw<DownloadPolicy>({ ...DEFAULT_DOWNLOAD_POLICY });
let policySaving = $state(false);
let readyRevision = $state(0);
const songStateSlots = new Map<number, SongStateSlot>();

let lastVersion: number | null = null;
let readySongCount = 0;
let pickedCollectionSongIds: ReadonlySet<number> = EMPTY_SONG_IDS;
let librarySyncInFlight: Promise<void> | null = null;
let account: string | null = null;
let listening = false;

function createSlot(songId: number, initial: DownloadState | null): SongStateSlot {
  const slot = new SongStateSlot(initial, () => {
    if (slot.peek() === null && songStateSlots.get(songId) === slot) {
      songStateSlots.delete(songId);
    }
  });
  return slot;
}

/** The ids as a set, or null when they are the ones `prev` already holds. */
function changedIds<T>(prev: ReadonlySet<T>, ids: Iterable<T>): ReadonlySet<T> | null {
  const next = new Set(ids);
  if (next.size !== prev.size) return next;
  for (const id of next) {
    if (!prev.has(id)) return next;
  }
  return null;
}

function nextReadyPicked(prev: readonly number[], next: DownloadLibrary): readonly number[] | null {
  const picked = next.collections.find((collection) => collection.id === PICKED_COLLECTION_ID);
  if (!picked || picked.songIds.length === 0) {
    return prev.length === 0 ? null : EMPTY_READY_PICKED;
  }
  const ready: number[] = [];
  for (const id of picked.songIds) {
    if (next.songs.get(id)?.state === 'ready') ready.push(id);
  }
  if (ready.length === 0) {
    return prev.length === 0 ? null : EMPTY_READY_PICKED;
  }
  if (ready.length === prev.length) {
    let same = true;
    for (let i = 0; i < ready.length; i++) {
      if (ready[i] !== prev[i]) {
        same = false;
        break;
      }
    }
    if (same) return null;
  }
  return ready;
}

function buildPickedSongIdSet(collections: DownloadLibrary['collections']): ReadonlySet<number> {
  const picked = collections.find((collection) => collection.id === PICKED_COLLECTION_ID);
  return picked && picked.songIds.length > 0 ? new Set(picked.songIds) : EMPTY_SONG_IDS;
}

playerStore.setDownloadedCheck((songId) => library.songs.get(songId)?.state === 'ready');

function applyLibrary(next: DownloadLibrary): void {
  const prevSongs = songsMap;
  songsMap = new Map(next.songs);
  const normalized: DownloadLibrary = {
    ...next,
    songs: songsMap
  };
  library = normalized;
  lastVersion = next.version ?? null;
  pickedCollectionSongIds = buildPickedSongIdSet(next.collections);

  const updatedCollections = changedIds(
    downloadedCollectionIds,
    next.collections.map((c) => c.id)
  );
  if (updatedCollections !== null) downloadedCollectionIds = updatedCollections;

  const updatedSongs = changedIds(downloadedSongIds, songsMap.keys());
  if (updatedSongs !== null) downloadedSongIds = updatedSongs;

  const updatedReadyPicked = nextReadyPicked(readyPickedSongIds, normalized);
  if (updatedReadyPicked !== null) readyPickedSongIds = updatedReadyPicked;

  if (waitsForWifi !== next.waitsForWifi) waitsForWifi = next.waitsForWifi;
  const nextMetered = next.metered ?? next.waitsForWifi;
  if (metered !== nextMetered) metered = nextMetered;

  let readyCount = 0;
  let readySetChanged = false;
  for (const [id, song] of songsMap) {
    if (song.state === 'ready') {
      readyCount += 1;
      if (prevSongs.get(id)?.state !== 'ready') readySetChanged = true;
    } else if (prevSongs.get(id)?.state === 'ready') {
      readySetChanged = true;
    }
    const slot = songStateSlots.get(id);
    if (slot) {
      slot.set(song.state);
    } else {
      songStateSlots.set(id, createSlot(id, song.state));
    }
  }
  for (const [id, slot] of songStateSlots) {
    if (!songsMap.has(id)) {
      if (prevSongs.get(id)?.state === 'ready') readySetChanged = true;
      slot.set(null);
      songStateSlots.delete(id);
    }
  }
  if (!readySetChanged && readyCount !== readySongCount) readySetChanged = true;
  readySongCount = readyCount;
  if (readySetChanged) readyRevision += 1;
  const nextHasReady = readySongCount > 0;
  if (hasReady !== nextHasReady) hasReady = nextHasReady;
  playerStore.downloadsChanged();
}

function applyDelta(delta: DownloadDelta): void {
  const readyBefore = readySongCount;
  let readySetChanged = false;
  let songIdSetChanged = false;
  let pickedAffected = delta.collections !== null;

  for (const id of delta.removedSongIds) {
    const prev = songsMap.get(id);
    if (!prev) continue;
    songIdSetChanged = true;
    if (prev.state === 'ready') {
      readySongCount -= 1;
      readySetChanged = true;
    }
    if (!pickedAffected && pickedCollectionSongIds.has(id)) {
      pickedAffected = true;
    }
    songsMap.delete(id);
    const slot = songStateSlots.get(id);
    if (slot) {
      slot.set(null);
      songStateSlots.delete(id);
    }
  }

  for (const [id, song] of delta.songs) {
    const prev = songsMap.get(id);
    if (!prev) {
      songIdSetChanged = true;
      if (song.state === 'ready') {
        readySongCount += 1;
        readySetChanged = true;
      }
    } else if (prev.state !== song.state) {
      if (prev.state === 'ready') {
        readySongCount -= 1;
        readySetChanged = true;
      }
      if (song.state === 'ready') {
        readySongCount += 1;
        readySetChanged = true;
      }
    }
    if (!pickedAffected && pickedCollectionSongIds.has(id) && prev?.state !== song.state) {
      pickedAffected = true;
    }
    songsMap.set(id, song);

    const slot = songStateSlots.get(id);
    if (slot) {
      slot.set(song.state);
    } else {
      songStateSlots.set(id, createSlot(id, song.state));
    }
  }

  const nextCollections = delta.collections ?? library.collections;
  if (delta.collections !== null) {
    const updatedCollections = changedIds(
      downloadedCollectionIds,
      nextCollections.map((c) => c.id)
    );
    if (updatedCollections !== null) downloadedCollectionIds = updatedCollections;
    pickedCollectionSongIds = buildPickedSongIdSet(nextCollections);
  }

  const nextLibrary: DownloadLibrary = {
    songs: songsMap,
    collections: nextCollections,
    bytes: delta.bytes,
    waitsForWifi: delta.waitsForWifi,
    ...(delta.metered !== undefined ? { metered: delta.metered } : {}),
    version: delta.version
  };
  library = nextLibrary;
  lastVersion = delta.version;

  if (songIdSetChanged) {
    downloadedSongIds = songsMap.size === 0 ? EMPTY_SONG_IDS : new Set(songsMap.keys());
  }

  if (pickedAffected) {
    const updatedReadyPicked = nextReadyPicked(readyPickedSongIds, nextLibrary);
    if (updatedReadyPicked !== null) readyPickedSongIds = updatedReadyPicked;
  }

  if (readySetChanged) readyRevision += 1;
  const nextHasReady = readySongCount > 0;
  if (hasReady !== nextHasReady) hasReady = nextHasReady;

  if (waitsForWifi !== delta.waitsForWifi) waitsForWifi = delta.waitsForWifi;
  const nextMetered = delta.metered ?? delta.waitsForWifi;
  if (metered !== nextMetered) metered = nextMetered;
  if (readySongCount !== readyBefore) playerStore.downloadsChanged();
}

async function ask(method: string, options?: Record<string, unknown>): Promise<void> {
  const plugin = downloadsPlugin();
  if (plugin)
    applyLibrary(parseDownloads(await plugin.call(method, { ...options, compact: true })));
}

function closeAccount(): void {
  librarySyncInFlight = null;
  policy = { ...DEFAULT_DOWNLOAD_POLICY };
  applyLibrary(EMPTY_DOWNLOADS);
  account = null;
}

function syncLibrary(): Promise<void> {
  if (librarySyncInFlight) return librarySyncInFlight;
  librarySyncInFlight = ask('library').finally(() => {
    librarySyncInFlight = null;
  });
  return librarySyncInFlight;
}

function handleChanged(raw: unknown): void {
  const delta = parseDownloadDelta(raw);
  if (!delta || delta.fullSync || lastVersion === null || delta.baseVersion !== lastVersion) {
    void syncLibrary().catch(() => {});
    return;
  }
  applyDelta(delta);
}

/** What the user picked, for the songs that are not on the phone yet. */
let quality = $state<StreamQuality>(readDownloadQuality());
/** Whether this app build can keep anything but the original. */
let picksQuality = $state(false);

/**
 * How `song` is kept in `wanted` quality: the version, and about how big it is. A song that is
 * already as small as the compressed version would be is kept as it is.
 */
function versionOf(song: ApiSong, playable: PlayerSong, wanted: StreamQuality) {
  const { url, converted } = playerStore.sourceFor(playable);
  const seconds = song.durationSeconds ?? 0;
  const original = {
    url,
    source: undefined,
    extension: converted ? 'wav' : (formatOf(song.extension) ?? ''),
    bytes: converted ? seconds * WAV_BYTES_PER_SECOND : song.fileSizeBytes
  };
  if (wanted === 'original' || !picksQuality || seconds <= 0) return original;
  const bytes = seconds * wanted * 125; // kbit/s to bytes per second
  if (bytes >= original.bytes) return original;
  // AAC on both platforms: every phone the app runs on plays it from a file.
  const source = transcodedStreamUrl(playable.streamUrl, 'aac', wanted, false);
  return { url, source, extension: 'm4a', bytes };
}

function request(
  song: ApiSong,
  fallbackArtist: string,
  wanted: StreamQuality = quality
): DownloadRequest {
  const playable = toPlayerSong(song, fallbackArtist);
  const { url, source, extension } = versionOf(song, playable, wanted);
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
    extension,
    ...(source ? { source: absolute(source) } : {})
  };
}

const fallbackArtistOf = (song: ApiSong) => song.albumArtist?.trim() || 'Unknown Artist';

const readySongIds = $derived.by(() => {
  const ids: number[] = [];
  for (const [id, song] of library.songs) if (song.state === 'ready') ids.push(id);
  return ids;
});

export const downloadsStore = {
  get readySongIds() {
    return readySongIds;
  },
  /** Not reactive: the plugin is there from the page's first script or not at all. */
  get available(): boolean {
    return downloadsPlugin() !== null;
  },
  get library(): DownloadLibrary {
    return library;
  },
  get downloadedCollectionIds(): ReadonlySet<string> {
    return downloadedCollectionIds;
  },
  get downloadedSongIds(): ReadonlySet<number> {
    return downloadedSongIds;
  },
  get readyPickedSongIds(): readonly number[] {
    return readyPickedSongIds;
  },
  get hasReady(): boolean {
    return hasReady;
  },
  get readyRevision(): number {
    return readyRevision;
  },
  get waitsForWifi(): boolean {
    return waitsForWifi;
  },
  get metered(): boolean {
    return metered;
  },
  get policy(): DownloadPolicy {
    return policy;
  },
  get policySaving(): boolean {
    return policySaving;
  },
  get canSetPolicy(): boolean {
    return canSetDownloadPolicy();
  },

  async loadPolicy(): Promise<DownloadPolicy> {
    const next = await getDownloadPolicy();
    policy = next;
    return next;
  },

  async setPolicy(patch: Partial<DownloadPolicy>): Promise<DownloadPolicy | null> {
    if (!canSetDownloadPolicy()) return null;
    policySaving = true;
    try {
      const next = await setDownloadPolicy(patch);
      if (next) policy = next;
      return next;
    } finally {
      policySaving = false;
    }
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
    rememberPhoneAccount(userId);
    if (!listening) {
      listening = true;
      plugin.listen('changed', handleChanged);
    }
    try {
      await ask('open', { owner: `${location.origin}|${userId}` });
      await Promise.all([this.freeBytes(), this.loadPolicy()]);
    } catch (err) {
      account = null;
      if (options?.force) throw err;
    }
  },

  restoreOffline(userId: string, saved: DownloadLibrary) {
    account = userId;
    applyLibrary(saved);
    if (!listening) {
      listening = true;
      downloadsPlugin()?.listen('changed', handleChanged);
    }
  },

  /** Where this song's download stands, or null when it was never asked for. */
  stateOf(songId: number): DownloadState | null {
    let slot = songStateSlots.get(songId);
    if (!$effect.tracking()) {
      return slot?.peek() ?? null;
    }
    if (!slot) {
      slot = createSlot(songId, null);
      songStateSlots.set(songId, slot);
    }
    return slot.value;
  },

  /** Room left on the phone, null when the app does not say. Also learns whether it can compress. */
  async freeBytes(): Promise<number | null> {
    const storage = await deviceStorage();
    picksQuality = storage.compressed;
    return storage.freeBytes;
  },

  /** False on an app build that only keeps originals. */
  get picksQuality(): boolean {
    return picksQuality;
  },
  /** The quality new downloads are kept in. Songs that are already here stay as they are. */
  get quality(): StreamQuality {
    return picksQuality ? quality : 'original';
  },
  setQuality(next: StreamQuality): void {
    quality = next;
    try {
      localStorage.setItem(DOWNLOAD_QUALITY_STORAGE_KEY, String(next));
    } catch {
      // Quota or privacy mode: remembered for this page only.
    }
  },

  /** About how much room these songs take. A converted one is stored as WAV, whatever it was. */
  sizeOf(songs: readonly ApiSong[], wanted: StreamQuality = quality): number {
    let bytes = 0;
    for (const song of songs) {
      bytes += versionOf(song, toPlayerSong(song, fallbackArtistOf(song)), wanted).bytes;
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
  keep(
    collection: DownloadCollection,
    songs: readonly ApiSong[],
    wanted?: StreamQuality
  ): Promise<void> {
    const artwork = coverThumbUrl(collection.artwork, 512);
    return ask('keep', {
      collection: {
        ...collection,
        artwork: artwork ? new URL(artwork, location.href).href : null
      },
      songs: songs.map((song) => request(song, fallbackArtistOf(song), wanted))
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

  /**
   * Moves every failed song back to waiting so the device fetches them again, in `wanted`
   * (the saved quality when left out) for those that `known` has.
   */
  retryFailed(
    known: ReadonlyMap<number, ApiSong> = new Map(),
    wanted?: StreamQuality
  ): Promise<void> {
    const songs: DownloadRequest[] = [];
    for (const [id, { state }] of library.songs) {
      const song = state === 'failed' && picksQuality ? known.get(id) : undefined;
      if (song) songs.push(request(song, fallbackArtistOf(song), wanted));
    }
    return ask('retryFailed', songs.length > 0 ? { songs } : undefined);
  },

  /** The account left this phone, and its music with it. */
  async forget(): Promise<void> {
    if (account && hasMethod('Downloads', 'clearOfflineLibrary')) {
      await downloadsPlugin()
        ?.call('clearOfflineLibrary', {
          owner: `${location.origin}|${account}`
        })
        .catch(() => {});
    }
    const leaving = account;
    await ask('removeAll').then(
      () => leaving && forgetPhoneAccount(leaving),
      () => {}
    );
    closeAccount();
  },

  /**
   * Remove what this phone keeps for `userId`, signed in or not. Throws when that did not finish,
   * so it can be tried again. An app build without `removeOwner` can only empty the account it has
   * open, so there this opens `userId` and leaves no account open.
   */
  async removeAccount(userId: string): Promise<void> {
    const owner = `${location.origin}|${userId}`;
    if (hasMethod('Downloads', 'removeOwner')) {
      await downloadsPlugin()?.call('removeOwner', { owner });
      if (account === userId) closeAccount();
      return;
    }
    account = userId;
    await ask('open', { owner });
    // `removeAll` empties whichever account the phone has open, and another may have signed in.
    if (account !== userId) throw new Error('Another account was opened');
    await ask('removeAll');
    if (hasMethod('Downloads', 'clearOfflineLibrary'))
      await downloadsPlugin()?.call('clearOfflineLibrary', { owner });
    if (account === userId) closeAccount();
  }
};
