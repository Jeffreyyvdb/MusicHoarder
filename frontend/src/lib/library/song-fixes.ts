import type { ApiSong } from '#lib/api/songs.ts';
import { canEditLibrary, isAdmin } from '#lib/auth/capabilities.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import { offersMusicSources } from '#lib/native/ios-limits.ts';

/** What a song's menus offer when it is the wrong one. */
export function songFixes(
  user: Pick<SessionUser, 'role' | 'isAdmin'> | null | undefined,
  song: Pick<ApiSong, 'sharedByUserId' | 'originKind'>
): { report: boolean; remove: boolean } {
  const own = canEditLibrary(user) && !song.sharedByUserId;
  return {
    report: own && offersMusicSources() && song.originKind === 'Downloaded',
    // Not for an admin: the file stays, and the next scan of their folders would bring the song back.
    // A report deletes the file with it.
    remove: own && !isAdmin(user)
  };
}
