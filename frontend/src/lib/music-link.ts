/**
 * Detects whether a pasted query looks like a Spotify, Deezer, or YouTube music link that
 * `AddFromUrlDialog` can resolve (a track, video, or playlist).
 */

const MUSIC_HOSTS: readonly string[] = [
  'open.spotify.com',
  'play.spotify.com',
  'spotify.link',
  'deezer.com',
  'www.deezer.com',
  'link.deezer.com',
  'dzr.page.link',
  'deezer.page.link',
  'youtube.com',
  'www.youtube.com',
  'm.youtube.com',
  'music.youtube.com',
  'youtu.be'
];

const SPOTIFY_URI_RE = /^spotify:(?:track|playlist):[A-Za-z0-9]+$/;

/**
 * Returns the trimmed URL/URI when `raw` is a Spotify, Deezer, or YouTube link, or `null`
 * otherwise. Rejects whitespace-containing strings and bare homepages with no path/query.
 */
export function parseMusicLink(raw: string): string | null {
  const trimmed = raw.trim();
  if (!trimmed || /\s/.test(trimmed)) return null;

  if (SPOTIFY_URI_RE.test(trimmed)) return trimmed;

  let parsed: URL;
  try {
    parsed = new URL(trimmed);
  } catch {
    return null;
  }

  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return null;

  const host = parsed.hostname.toLowerCase();
  if (!MUSIC_HOSTS.includes(host)) return null;

  // Require a non-root path or query so bare "https://youtube.com" does not hijack search.
  const hasPath = parsed.pathname.length > 1;
  const hasQuery = parsed.search.length > 1;
  if (!hasPath && !hasQuery) return null;

  return trimmed;
}
