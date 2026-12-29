import type { CatalogTrack } from '#lib/api-client.ts';
import { catalogFullUrl } from '#lib/media-urls.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

/** A Deezer id as the catalog routes take it: digits only, and short enough to be an exact number. */
export function isCatalogId(value: unknown): value is string {
  return typeof value === 'string' && /^\d{1,15}$/.test(value);
}

/** Whether a player entry streams from the catalog rather than from the library. */
export function isCatalogSong<T extends { catalogId?: string }>(
  song: T
): song is T & { catalogId: string } {
  return song.catalogId !== undefined;
}

export function isCatalogSongId(id: number | null | undefined): boolean {
  return id != null && id < 0;
}

/** The list-sized cover Deezer's search gives, in the size Now Playing fills a screen with. */
function playerCover(url: string | null): string | null {
  return url?.replace(/\/250x250-(?=[^/]*$)/, '/1000x1000-') ?? null;
}

export function catalogPlayerSong(
  track: Pick<CatalogTrack, 'deezerId' | 'title' | 'artist' | 'album' | 'coverUrl'>
): PlayerSong {
  return {
    id: -Number(track.deezerId),
    title: track.title,
    artist: track.artist,
    streamUrl: catalogFullUrl(track.deezerId),
    coverUrl: playerCover(track.coverUrl),
    album: track.album,
    catalogId: track.deezerId
  };
}
