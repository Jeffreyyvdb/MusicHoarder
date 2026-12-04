import { toPlayerSong, type ApiSong, type CatalogTrack } from '#lib/api-client.ts';
import { catalogPlayerSong } from '#lib/catalog-song.ts';
import { ownedSong } from '#lib/catalog-match.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';
import { artistOf } from '#lib/track-list-view.svelte.ts';

export function catalogQueueEntry(
  track: CatalogTrack,
  owned: ReadonlyMap<string, ApiSong>
): PlayerSong {
  const song = ownedSong(owned, track);
  return song ? toPlayerSong(song, artistOf(song)) : catalogPlayerSong(track);
}

export function totalSeconds(tracks: readonly Pick<CatalogTrack, 'durationMs'>[]): number {
  return Math.round(tracks.reduce((sum, t) => sum + t.durationMs, 0) / 1000);
}
