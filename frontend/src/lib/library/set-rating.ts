import { toast } from 'svelte-sonner';
import { songsStore } from '#lib/stores/songs.svelte.ts';

/** Sets or clears a song's 1–5 star rating; a refused change shows as a toast. */
export async function setRatingWithToast(songId: number, rating: number | null): Promise<void> {
  try {
    await songsStore.setRating(songId, rating);
  } catch (err) {
    toast.error('Could not update rating', {
      description: err instanceof Error ? err.message : undefined
    });
  }
}
