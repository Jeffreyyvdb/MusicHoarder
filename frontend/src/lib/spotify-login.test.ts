import { describe, expect, it } from 'vitest';
import type { SpotifyStatusResponse } from '#lib/api-client.ts';
import { formatDate } from '#lib/formatters.ts';
import { SPOTIFY_LOGIN_ENDED, spotifyLoginNotice } from '#lib/spotify-login.ts';

const NOW = Date.parse('2026-12-22T12:00:00Z');
const connected: SpotifyStatusResponse = {
  connected: true,
  connectedAt: '2026-07-01T00:00:00Z',
  hasCredentials: true,
  tokenExpired: false,
  canSaveLikes: true,
  reconnectNeeded: false,
  loginExpiresAt: null,
  loginExpiresSoon: false
};

describe('spotifyLoginNotice', () => {
  it('says nothing while there is nothing to do', () => {
    expect(spotifyLoginNotice(null, NOW)).toBeNull();
    expect(spotifyLoginNotice(connected, NOW)).toBeNull();
    expect(
      spotifyLoginNotice({ ...connected, loginExpiresAt: '2027-05-01T00:00:00Z' }, NOW)
    ).toBeNull();
    expect(spotifyLoginNotice({ ...connected, connected: false }, NOW)).toBeNull();
  });

  it('says syncing stopped once Spotify ended the login', () => {
    expect(spotifyLoginNotice({ ...connected, connected: false, reconnectNeeded: true }, NOW)).toBe(
      SPOTIFY_LOGIN_ENDED
    );
  });

  it('names the date shortly before the end', () => {
    const loginExpiresAt = '2027-01-01T12:00:00Z';
    expect(
      spotifyLoginNotice({ ...connected, loginExpiresSoon: true, loginExpiresAt }, NOW)
    ).toContain(`Reconnect before ${formatDate(loginExpiresAt)}`);
  });

  it('does not claim a still working login has ended when its date passes', () => {
    const notice = spotifyLoginNotice(
      { ...connected, loginExpiresSoon: true, loginExpiresAt: '2026-12-01T12:00:00Z' },
      NOW
    );
    expect(notice).toContain('Reconnect now');
    expect(notice).not.toContain('ended');
  });
});
