import { untrack } from 'svelte';
import {
  fetchCatalogTrack,
  importTrack,
  withdrawImportLike,
  type CatalogTrack,
  type ImportTrackResult
} from '#lib/api-client.ts';
import { ApiError } from '#lib/api/core.ts';
import { messageOf } from '#lib/artist-discography.ts';
import { wishlistLabel } from '#lib/catalog-status.ts';
import { toast } from 'svelte-sonner';

// Adding catalog tracks to the wishlist, shared by every catalog row and Now Playing, so
// all show the same state for a track and an add from any of them is one request.

/** The tracks shown so far, so Now Playing can add the one it is playing. */
let known = $state.raw<ReadonlyMap<string, CatalogTrack>>(new Map());
let adding = $state.raw<ReadonlySet<string>>(new Set());
/** The wishlist status each track was left in by an add made here. */
let added = $state.raw<ReadonlyMap<string, string>>(new Map());
/** Likes given or taken back here since the track was last read. */
let liked = $state.raw<ReadonlyMap<string, boolean>>(new Map());
/** The request each add made here belongs to. */
const itemIds = new Map<string, number>();
const reading = new Set<string>();

const ARRIVES = 'It downloads in the background.';

/**
 * A search's tracks. They are added to what is known rather than replacing it, so the track the
 * player is on stays addable after a search that no longer lists it. A track's fresh
 * wishlist status also replaces the one an earlier add left here (a queued download may since
 * have found nothing, and must be addable again), unless an add for it is still under way.
 */
function remember(tracks: readonly CatalogTrack[]): void {
  // Reads what it writes: untracked, so an effect that calls it does not feed itself.
  untrack(() => {
    known = new Map([...known, ...tracks.map((t) => [t.deezerId, t] as const)]);
    const fresh = new Set(tracks.map((t) => t.deezerId));
    added = new Map([...added].filter(([id]) => !fresh.has(id) || adding.has(id)));
    liked = new Map([...liked].filter(([id]) => !fresh.has(id) || adding.has(id)));
  });
}

/** The word shown instead of Add (a status, or "Queued"), or null when the track can be added. */
function labelOf(track: CatalogTrack): string | null {
  const status = added.get(track.deezerId);
  if (status !== undefined)
    return status === 'Pending' ? 'Queued' : (wishlistLabel(status) ?? 'Queued');
  return wishlistLabel(track.wishlistStatus);
}

function canAdd(track: CatalogTrack): boolean {
  return !adding.has(track.deezerId) && labelOf(track) === null;
}

/** The song a track's request delivered, as far as this page knows. */
function songIdOf(deezerId: string): number | null {
  return known.get(deezerId)?.songId ?? null;
}

/** Whether the track is liked while the library does not have it yet. */
function isLiked(track: CatalogTrack): boolean {
  return liked.get(track.deezerId) ?? known.get(track.deezerId)?.likeWaiting ?? false;
}

function setLiked(deezerId: string, value: boolean): void {
  liked = new Map([...liked, [deezerId, value]]);
}

/**
 * Reads a track the player knows only by its id (after a reload, a queue has names and ids), so it
 * can be added and liked. Quiet when that fails: the controls then stay off.
 */
function know(deezerId: string): void {
  untrack(() => {
    if (known.has(deezerId) || reading.has(deezerId)) return;
    reading.add(deezerId);
    // oxlint-disable-next-line local/no-silent-fetch-catch -- best effort: the song plays without it
    void fetchCatalogTrack(deezerId)
      .then((track) => remember([track]))
      .catch(() => {})
      .finally(() => reading.delete(deezerId));
  });
}

/** Asks for the song, with what to do once it is here. The request is made once per track at a time. */
async function request(
  track: CatalogTrack,
  wish: { like?: true; playlistId?: number } = {}
): Promise<ImportTrackResult> {
  adding = new Set([...adding, track.deezerId]);
  try {
    const result = await importTrack({
      deezerTrackId: track.deezerId,
      title: track.title,
      artist: track.artist,
      album: track.album,
      durationMs: track.durationMs,
      coverUrl: track.coverUrl,
      ...wish
    });
    added = new Map([...added, [track.deezerId, result.status ?? 'Pending']]);
    itemIds.set(track.deezerId, result.wishlistItemId);
    return result;
  } finally {
    adding = new Set([...adding].filter((id) => id !== track.deezerId));
  }
}

async function add(track: CatalogTrack): Promise<void> {
  if (!canAdd(track)) return;
  try {
    const result = await request(track);
    const already = wishlistLabel(result.status);
    if (already && result.status !== 'Pending') {
      toast(`${track.title} is already on the wishlist`, {
        description: already
      });
    } else {
      toast.success(`Added ${track.title}`, { description: ARRIVES });
    }
  } catch (err) {
    toast.error(messageOf(err, 'Could not add that song.'));
  }
}

async function like(track: CatalogTrack): Promise<void> {
  if (adding.has(track.deezerId)) return;
  const wanted = labelOf(track) === null;
  setLiked(track.deezerId, true);
  try {
    await request(track, { like: true });
    if (wanted)
      toast.success(`Added ${track.title} to favourites`, {
        description: ARRIVES
      });
  } catch (err) {
    setLiked(track.deezerId, false);
    toast.error(messageOf(err, 'Could not add that song to favourites.'));
  }
}

/** Takes the like back. Answers the song's id when it is in the library by now, and keeps the like. */
async function withdrawLike(track: CatalogTrack): Promise<number | null> {
  const id = track.deezerId;
  const itemId = itemIds.get(id) ?? known.get(id)?.wishlistItemId;
  if (itemId == null || adding.has(id)) return null;
  setLiked(id, false);
  try {
    return (await withdrawImportLike(itemId)).songId;
  } catch (err) {
    // The request was removed, and the like with it.
    if (err instanceof ApiError && err.status === 404) return null;
    setLiked(id, true);
    throw err;
  }
}

/** Asks for the song and puts it on the playlist when it arrives. Throws when it was refused. */
async function addToPlaylist(track: CatalogTrack, playlistId: number): Promise<void> {
  await request(track, { playlistId });
}

/** Forgets everything, at sign-out: it belongs to the account that saw it. */
function reset(): void {
  known = new Map();
  adding = new Set();
  added = new Map();
  liked = new Map();
  itemIds.clear();
}

export const catalogAdds = {
  remember,
  know,
  track: (deezerId: string): CatalogTrack | undefined => known.get(deezerId),
  songIdOf,
  isAdding: (deezerId: string): boolean => adding.has(deezerId),
  isLiked,
  /** Whether a song was asked for here since its state was last read. */
  hasAsked: (): boolean => added.size > 0,
  labelOf,
  canAdd,
  add,
  like,
  withdrawLike,
  addToPlaylist,
  reset
};
