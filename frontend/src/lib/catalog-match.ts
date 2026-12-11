import type { ApiSong, CatalogTrack } from '#lib/api-client.ts';
import { normalizeForSearch } from '#lib/search/match.ts';

const SEPARATOR = '\u0000';

function keyOf(title: string, artist: string): string | null {
  const t = normalizeForSearch(title);
  const a = normalizeForSearch(artist);
  return t && a ? `${t}${SEPARATOR}${a}` : null;
}

type OwnedRow = Pick<ApiSong, 'title' | 'artist' | 'artists' | 'sharedByUserId'>;

/**
 * The songs this account owns, by folded title + lead artist. A catalog result names one artist,
 * while a row may credit several in `artist`, so each row is indexed under its whole credit and
 * under its first discrete credit. A song shared by someone else is not in the account's library.
 * Where two rows fold alike, the first one stands for both.
 */
export function buildOwnedIndex<T extends OwnedRow>(songs: readonly T[]): ReadonlyMap<string, T> {
  const index = new Map<string, T>();
  for (const song of songs) {
    if (song.sharedByUserId || !song.title) continue;
    const credits = [song.artist, song.artists?.split(';')[0]];
    for (const credit of credits) {
      const key = credit ? keyOf(song.title, credit) : null;
      if (key && !index.has(key)) index.set(key, song);
    }
  }
  return index;
}

export function ownedSong<T>(
  index: ReadonlyMap<string, T>,
  track: Pick<CatalogTrack, 'title' | 'artist'>
): T | undefined {
  const key = keyOf(track.title, track.artist);
  return key === null ? undefined : index.get(key);
}

export function isInLibrary(
  index: ReadonlyMap<string, unknown>,
  track: Pick<CatalogTrack, 'title' | 'artist'>
): boolean {
  return ownedSong(index, track) !== undefined;
}
