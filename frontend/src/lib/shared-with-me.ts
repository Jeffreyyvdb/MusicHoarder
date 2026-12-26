import type { AlbumSummary, ApiSong, Grantor } from '#lib/api/songs.ts';

/** The page listing everyone who shares music with this account. */
export const SHARED_WITH_ME_PATH = '/shared-with-me';

/** Everything one person shares, as a track list. */
export function sharedTracksHref(grantorId: string): string {
  return `/tracks?from=${encodeURIComponent(grantorId)}`;
}

/** A person who never set a name is "someone": never their email, which would publish it. */
export function grantorName(grantor: Pick<Grantor, 'displayName'> | null | undefined): string {
  return grantor?.displayName?.trim() || 'someone';
}

/** "Alex", "Alex and Sam", "Alex and 2 others"; empty when nobody shares anything. */
export function formatGrantorNames(grantors: ReadonlyArray<Pick<Grantor, 'displayName'>>): string {
  const names = grantors.map(grantorName);
  if (names.length <= 1) return names[0] ?? '';
  if (names.length === 2) return `${names[0]} and ${names[1]}`;
  return `${names[0]} and ${names.length - 1} others`;
}

export type SharedLibrary = { grantor: Grantor; albumCount: number; trackCount: number };

/**
 * Each person with what they share. Counted from the built rows, not `Grantor.songCount`: an album
 * grant can hold songs that are not built yet, which no list shows.
 */
export function summarizeSharedLibraries(
  grantors: readonly Grantor[],
  builtSongs: readonly ApiSong[],
  albums: readonly AlbumSummary[]
): SharedLibrary[] {
  const byId = new Map(
    grantors.map((grantor) => [grantor.userId, { grantor, albumCount: 0, trackCount: 0 }])
  );
  for (const song of builtSongs) {
    const library = song.sharedByUserId ? byId.get(song.sharedByUserId) : undefined;
    if (library) library.trackCount += 1;
  }
  for (const album of albums) {
    for (const id of new Set(album.songs.map((song) => song.sharedByUserId))) {
      const library = id ? byId.get(id) : undefined;
      if (library) library.albumCount += 1;
    }
  }
  return [...byId.values()];
}
