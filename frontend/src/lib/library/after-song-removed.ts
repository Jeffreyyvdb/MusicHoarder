import { playerStore } from '#lib/stores/player.svelte.ts';
import { songsStore } from '#lib/stores/songs.svelte.ts';

/** Moves playback off a song that has just left the library, and reloads the list without it. */
export function afterSongRemoved(songId: number): void {
  if (playerStore.currentSong?.id === songId) {
    if (playerStore.hasNext) playerStore.moveOnFromRemovedSong();
    else playerStore.stop();
  }
  void songsStore.loadSongs({ silent: true });
}
