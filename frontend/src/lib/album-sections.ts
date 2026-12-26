import type { ApiSong } from '#lib/api-client.ts';

/**
 * A song is "built"/clean when the server says it reached the destination library.
 * Every row carries `isBuilt`; shared rows omit `destinationPath`, so the client trusts that flag.
 */
export function isBuiltSong(s: ApiSong): boolean {
  return s.isBuilt === true;
}
