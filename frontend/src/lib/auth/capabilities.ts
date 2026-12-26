import { offersMusicSources } from '#lib/native/ios-limits.ts';
import type { Capability, SessionUser } from './session-types';

/**
 * The one place the UI asks "may this person do X".
 *
 * <p>Two rules worth knowing before you add a check:</p>
 *
 * 1. Never branch on `user.role` for what someone may do: it is for display. Use
 *    {@link isAdmin} or {@link can}.
 * 2. These are display decisions only. Every one of them is enforced server-side as well —
 *    hiding a button is a courtesy, not a control.
 */

/** True for an administrator. Falls back to the role for a payload that lacks `isAdmin`. */
export function isAdmin(user: Pick<SessionUser, 'role' | 'isAdmin'> | null | undefined): boolean {
  if (!user) return false;
  return user.isAdmin ?? user.role === 'Admin';
}

/** True for the shared demo login, which is read-only and shared by every visitor. */
export function isDemo(user: Pick<SessionUser, 'role'> | null | undefined): boolean {
  return user?.role === 'Demo';
}

/**
 * True when the person holds `capability`. Admins hold everything, which the server already
 * folds into the effective set — the explicit {@link isAdmin} check here is only a fallback for
 * a payload from an API that predates capabilities.
 */
export function can(
  user: Pick<SessionUser, 'role' | 'isAdmin' | 'capabilities'> | null | undefined,
  capability: Capability
): boolean {
  if (!user) return false;
  if (isAdmin(user)) return true;
  return (user.capabilities ?? []).includes(capability);
}

/**
 * True when the person may request music here: an admin, or a non-demo account holding DownloadMusic,
 * outside the iOS app (which offers no music sources to anyone, see `#lib/native/ios-limits`).
 */
export function canRequestMusic(
  user: Pick<SessionUser, 'role' | 'isAdmin' | 'capabilities'> | null | undefined
): boolean {
  return offersMusicSources() && !isDemo(user) && can(user, 'DownloadMusic');
}

/**
 * True when the person may search the music catalog and stream songs the library does not have:
 * everyone signed in except the shared demo, outside the iOS app. Saving one is {@link canRequestMusic}.
 */
export function canStreamCatalog(user: Pick<SessionUser, 'role'> | null | undefined): boolean {
  return offersMusicSources() && user != null && !isDemo(user);
}

/**
 * True when the person may change which songs their own library holds: everyone signed in except the
 * shared demo. Whose row a song is comes from `sharedByUserId`, not from here.
 */
export function canEditLibrary(user: Pick<SessionUser, 'role'> | null | undefined): boolean {
  return user != null && !isDemo(user);
}

/** What to CALL an account in the UI: the wire role, or 'Anonymous' for none. */
export function roleLabel(role: string | null | undefined): string {
  switch (role) {
    case 'Admin':
      return 'Admin';
    case 'Member':
      return 'Member';
    case 'Demo':
      return 'Demo';
    default:
      return 'Anonymous';
  }
}
