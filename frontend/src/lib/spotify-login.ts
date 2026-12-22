import type { SpotifyStatusResponse } from '#lib/api-client.ts';
import { formatDate } from '#lib/formatters.ts';

export const SPOTIFY_LOGIN_ENDED =
  'Spotify ended this login, so syncing has stopped. Reconnect Spotify to start it again. Everything already synced is kept.';

/**
 * What the user should know about the Spotify login itself: that it ended, or that it is about to.
 * Null while there is nothing to do. Spotify ends every login about six months after the user
 * authorized it, and only a new authorization starts another.
 */
export function spotifyLoginNotice(
  status: SpotifyStatusResponse | null,
  now: number = Date.now()
): string | null {
  if (!status) return null;
  if (status.reconnectNeeded) return SPOTIFY_LOGIN_ENDED;
  if (!status.connected || !status.loginExpiresSoon || !status.loginExpiresAt) return null;
  // Past its date a login can still work, so this never says it has ended.
  const when =
    Date.parse(status.loginExpiresAt) > now ? `before ${formatDate(status.loginExpiresAt)}` : 'now';
  return `Spotify logins last about six months. Reconnect ${when} so syncing doesn’t stop.`;
}
