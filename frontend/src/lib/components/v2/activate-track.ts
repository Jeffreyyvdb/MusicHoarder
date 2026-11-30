import { playerStore } from '#lib/stores/player.svelte.ts';
import { songDetail } from '#lib/stores/song-detail.svelte.ts';
import { tapActionFor } from '#lib/track-list-view.svelte.ts';

/**
 * A row tap on a phone (the tap rule): a song that is not the
 * loaded one plays the list it sits in, from it (`play`, via `playerStore.startQueue`); the
 * loaded song opens Now Playing instead, resuming it if it was paused. A tap never pauses and
 * never restarts — the old row play button toggled pause, which is the wrong thing for a
 * whole-row target to do.
 */
export function activateTrack(songId: number, play: () => void, albumKey?: string): void {
  if (tapActionFor(songId, playerStore.currentSong?.id) === 'play') {
    play();
    return;
  }
  songDetail.open(songId, albumKey);
  if (!playerStore.isPlaying) playerStore.resume();
}
