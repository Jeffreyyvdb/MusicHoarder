import { toast } from 'svelte-sonner';
import { songsStore } from '#lib/stores/songs.svelte.ts';

/** Likes or unlikes a song; a refused change shows as a toast. */
export async function toggleLikeWithToast(songId: number): Promise<void> {
  try {
    await songsStore.toggleLike(songId);
  } catch (err) {
    toast.error('Could not update favourites', {
      description: err instanceof Error ? err.message : undefined
    });
  }
}
