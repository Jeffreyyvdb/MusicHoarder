import { toast } from 'svelte-sonner';
import type { ApiSong, CatalogTrack } from '#lib/api-client.ts';
import { unlikeSong } from '#lib/api/songs.ts';
import { messageOf } from '#lib/artist-discography.ts';
import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
import { buildOwnedIndex, ownedSong } from '#lib/catalog-match.ts';
import { toggleLikeWithToast } from '#lib/library/toggle-like.ts';
import { songsStore } from '#lib/stores/songs.svelte.ts';

// Where a catalog track meets the library: its own copy once there is one, and a favourite that is
// the song's when it is here and waits on the request when it is not.

type Named = Pick<CatalogTrack, 'deezerId' | 'title' | 'artist'>;

/** The library's copy of a catalog track: the one its request delivered, else one of the same name. */
export function libraryCopyOf(track: Named): ApiSong | undefined {
  const id = catalogAdds.songIdOf(track.deezerId);
  const delivered = id == null ? undefined : songsStore.songsById.get(id);
  return delivered ?? ownedSong(buildOwnedIndex(songsStore.builtSongs), track);
}

export function isCatalogLiked(track: CatalogTrack): boolean {
  const own = libraryCopyOf(track);
  return own ? Boolean(songsStore.likedAtOf(own)) : catalogAdds.isLiked(track);
}

/** Likes the library's copy, or asks for the song and likes it when it arrives; and back. */
export async function toggleCatalogLike(track: CatalogTrack): Promise<void> {
  const own = libraryCopyOf(track);
  if (own) return toggleLikeWithToast(own.id);
  if (!catalogAdds.isLiked(track)) {
    await catalogAdds.like(track);
    return;
  }
  try {
    const arrived = await catalogAdds.withdrawLike(track);
    // It arrived between this page's last look and now, so the like is on the song already.
    if (arrived !== null) await unlikeSong(arrived);
  } catch (err) {
    toast.error('Could not update favourites', {
      description: messageOf(err, 'Try again.')
    });
  }
}
