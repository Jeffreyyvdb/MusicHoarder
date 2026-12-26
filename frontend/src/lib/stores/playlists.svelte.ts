/**
 * The account's playlists — the ones made here and the ones that follow a collected Spotify, Deezer
 * or YouTube playlist — shared by the Playlists page, a playlist's page and the "Add to playlist"
 * sheet, so adding a song from a row updates the page behind it without another request.
 *
 * A playlist holds song ids; pages join them against `songsStore.songsById` (see
 * {@link playlistSongs}), the same way album cards join their track ids.
 */

import {
  addPlaylistCollaborator,
  addPlaylistSongs,
  createPlaylist,
  createSmartPlaylist,
  deletePlaylist,
  deletePlaylistCover,
  fetchPlaylists,
  importPlaylist as importPlaylistApi,
  leavePlaylist,
  type PlaylistCollaboratorRole,
  type PlaylistImportOptions,
  type PlaylistImportResult,
  removePlaylistCollaborator,
  removePlaylistSong,
  removePlaylistSongs,
  reorderPlaylistSongs,
  type SmartPlaylistRules,
  updatePlaylist,
  updatePlaylistCollaboratorRole,
  uploadPlaylistCover,
  updateSmartPlaylistRules,
  type LibraryPlaylist,
  type PlaylistRemoveSongsResult,
  type PlaylistSongsResult
} from '#lib/api/playlists.ts';
import type { ApiSong } from '#lib/api/songs.ts';
import { offlineStore } from './offline.svelte.ts';
import { baseCollator } from '#lib/collation.ts';
import { notifyWishlistActivity } from '#lib/wishlist-progress.ts';

let playlists = $state<LibraryPlaylist[]>([]);
let canExport = $state(false);
let isLoading = $state(false);
let error = $state<string | null>(null);
let hasLoaded = $state(false);
let loadedAt = 0;
let generation = 0;
let inFlight: Promise<void> | null = null;
/** Playlists put in place or taken out here, to tell a list that was read before one. */
let localChanges = 0;

const byId = $derived(new Map(playlists.map((p) => [p.id, p])));

/**
 * How long a loaded list is trusted when a page opens. A synced playlist grows as its downloads
 * land, so a visit after this asks again — in the background, over what is already shown.
 */
const REVALIDATE_AFTER_MS = 30_000;

async function load(opts?: { silent?: boolean }): Promise<void> {
  if (offlineStore.bundled) return;
  if (inFlight) return inFlight;
  const request = generation;
  inFlight = (async () => {
    if (!opts?.silent) isLoading = true;
    try {
      let response;
      let seen;
      do {
        // A change made here meanwhile is newer than the list on its way: read that one again.
        seen = localChanges;
        response = await fetchPlaylists();
        if (request !== generation) return;
      } while (seen !== localChanges);
      playlists = response.playlists;
      canExport = response.canExport;
      hasLoaded = true;
      loadedAt = Date.now();
      error = null;
    } catch (err) {
      if (request !== generation) return;
      error = err instanceof Error ? err.message : 'Could not load playlists';
    } finally {
      if (request === generation) {
        if (!opts?.silent) isLoading = false;
        inFlight = null;
      }
    }
  })();
  return inFlight;
}

/** A page opened: load when nothing is held, refresh quietly when the copy is stale. */
function revalidate(): void {
  if (!hasLoaded) void load();
  else if (Date.now() - loadedAt >= REVALIDATE_AFTER_MS) void load({ silent: true });
}

/** Put the server's copy of one playlist in place (or add it). */
function upsert(playlist: LibraryPlaylist): LibraryPlaylist {
  localChanges += 1;
  const index = playlists.findIndex((p) => p.id === playlist.id);
  if (index === -1) playlists = [...playlists, playlist].sort(byName);
  else playlists[index] = playlist;
  return playlist;
}

function byName(a: LibraryPlaylist, b: LibraryPlaylist): number {
  return baseCollator.compare(a.name, b.name) || a.id - b.id;
}

async function create(name: string, songIds: number[] = []): Promise<LibraryPlaylist> {
  return upsert(await createPlaylist(name, songIds));
}

async function createSmart(name: string, rules: SmartPlaylistRules): Promise<LibraryPlaylist> {
  return upsert(await createSmartPlaylist(name, rules));
}

async function updateSmartRules(
  id: number,
  rules: SmartPlaylistRules,
  name?: string
): Promise<LibraryPlaylist> {
  return upsert(await updateSmartPlaylistRules(id, rules, name));
}

async function importPlaylist(
  file: File,
  options: PlaylistImportOptions
): Promise<PlaylistImportResult> {
  const result = await importPlaylistApi(file, options);
  // A load already running may have read the list before the import.
  await inFlight;
  await load({ silent: true });
  if (result.requested > 0) notifyWishlistActivity();
  return result;
}

async function addSongs(id: number, songIds: number[]): Promise<PlaylistSongsResult> {
  const result = await addPlaylistSongs(id, songIds);
  upsert(result.playlist);
  return result;
}

async function removeSong(id: number, songId: number): Promise<LibraryPlaylist> {
  return upsert(await removePlaylistSong(id, songId));
}

async function removeSongs(id: number, songIds: number[]): Promise<PlaylistRemoveSongsResult> {
  const result = await removePlaylistSongs(id, songIds);
  upsert(result.playlist);
  return result;
}

async function reorder(id: number, songIds: number[]): Promise<LibraryPlaylist> {
  return upsert(await reorderPlaylistSongs(id, songIds));
}

async function updateDetails(
  id: number,
  patch: { name?: string; description?: string | null }
): Promise<LibraryPlaylist> {
  return upsert(await updatePlaylist(id, patch));
}

async function uploadCover(id: number, file: File): Promise<LibraryPlaylist> {
  return upsert(await uploadPlaylistCover(id, file));
}

async function removeCover(id: number): Promise<LibraryPlaylist> {
  return upsert(await deletePlaylistCover(id));
}

async function setExport(id: number, exportToLibrary: boolean): Promise<LibraryPlaylist> {
  return upsert(await updatePlaylist(id, { exportToLibrary }));
}

async function remove(id: number): Promise<void> {
  await deletePlaylist(id);
  localChanges += 1;
  playlists = playlists.filter((p) => p.id !== id);
}

async function addCollaborator(
  id: number,
  payload: { userId?: string; query?: string; role: PlaylistCollaboratorRole }
): Promise<LibraryPlaylist> {
  return upsert(await addPlaylistCollaborator(id, payload));
}

async function updateCollaboratorRole(
  id: number,
  userId: string,
  role: PlaylistCollaboratorRole
): Promise<LibraryPlaylist> {
  return upsert(await updatePlaylistCollaboratorRole(id, userId, role));
}

async function removeCollaborator(id: number, userId: string): Promise<LibraryPlaylist> {
  return upsert(await removePlaylistCollaborator(id, userId));
}

async function leave(id: number): Promise<void> {
  await leavePlaylist(id);
  localChanges += 1;
  playlists = playlists.filter((p) => p.id !== id);
}

/**
 * A playlist's songs in play order, joined against the library the client holds. Ids the list does
 * not hold (a song still loading, or one that left the library since) are skipped.
 */
export function playlistSongs(
  playlist: Pick<LibraryPlaylist, 'songIds'>,
  songsById: ReadonlyMap<number, ApiSong>
): ApiSong[] {
  const out: ApiSong[] = [];
  for (const id of playlist.songIds) {
    const song = songsById.get(id);
    if (song) out.push(song);
  }
  return out;
}

export const playlistsStore = {
  reset(saved?: LibraryPlaylist[]) {
    generation++;
    inFlight = null;
    playlists = saved ?? [];
    hasLoaded = saved !== undefined;
    loadedAt = saved ? Date.now() : 0;
    error = null;
    isLoading = canExport = false;
  },
  get playlists() {
    return playlists;
  },
  get byId() {
    return byId;
  },
  /** Whether this account's playlists can be written into the library (the library owner's). */
  get canExport() {
    return canExport;
  },
  get isLoading() {
    return isLoading;
  },
  get hasLoaded() {
    return hasLoaded;
  },
  get error() {
    return error;
  },
  load,
  revalidate,
  create,
  createSmart,
  updateSmartRules,
  importPlaylist,
  addSongs,
  removeSong,
  removeSongs,
  reorder,
  updateDetails,
  uploadCover,
  removeCover,
  setExport,
  remove,
  addCollaborator,
  updateCollaboratorRole,
  removeCollaborator,
  leave
};
