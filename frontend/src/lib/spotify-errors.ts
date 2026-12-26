/**
 * Maps Spotify OAuth callback `?spotify_error=` values to plain-language messages.
 *
 * Unknown or tampered query strings fall back to a generic sentence so unvalidated URL
 * parameters are never rendered verbatim in the alert banner.
 */

export const SPOTIFY_CALLBACK_ERROR_FALLBACK =
  'Could not connect to Spotify. Try again in a moment.';

export const SPOTIFY_CALLBACK_ERRORS: Record<string, string> = {
  access_denied: 'Spotify authorization was cancelled. Try connecting again when you are ready.',
  denied: 'Spotify authorization was cancelled. Try connecting again when you are ready.',
  invalid_client:
    'Spotify connection settings appear to be invalid. Check your client ID and secret.',
  invalid_scope: 'Spotify did not grant the required permissions. Try connecting again.',
  server_error: 'Spotify encountered a temporary error. Try again in a moment.',
  temporarily_unavailable: 'Spotify is temporarily unavailable. Try again in a moment.',
  'Authorization code missing.':
    'Spotify did not return an authorization code. Try connecting again.',
  missing_code: 'Spotify did not return an authorization code. Try connecting again.',
  'Invalid or expired OAuth state.':
    'Your Spotify connection session expired. Try connecting again.',
  invalid_state: 'Your Spotify connection session expired. Try connecting again.',
  'Could not complete Spotify connection.': SPOTIFY_CALLBACK_ERROR_FALLBACK
};

export function mapSpotifyCallbackError(code: string | null | undefined): string {
  if (!code) return SPOTIFY_CALLBACK_ERROR_FALLBACK;
  // Spotify's own answer comes with its description: "invalid_client: Invalid client secret".
  const known = [code, code.split(': ', 1)[0]].find((c) =>
    Object.hasOwn(SPOTIFY_CALLBACK_ERRORS, c)
  );
  return known ? SPOTIFY_CALLBACK_ERRORS[known] : SPOTIFY_CALLBACK_ERROR_FALLBACK;
}
