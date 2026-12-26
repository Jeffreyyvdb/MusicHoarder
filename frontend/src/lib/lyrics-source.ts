import { lrclibWebUrl } from '#lib/lrclib-url.ts';

export type LyricsOrigin = 'lrclib' | 'genius' | 'apple-music' | 'manual';

const GENIUS_ORIGIN = 'https://genius.com';
const APPLE_MUSIC_ORIGIN = 'https://music.apple.com';

/** The API sends the enum name ("Lrclib" | "Genius" | "AppleMusic" | "Manual"); anything else, or nothing, reads as LRCLIB. */
export function parseLyricsOrigin(raw: string | null | undefined): LyricsOrigin {
  switch (raw?.toLowerCase()) {
    case 'genius':
      return 'genius';
    case 'applemusic':
      return 'apple-music';
    case 'manual':
      return 'manual';
    default:
      return 'lrclib';
  }
}

export function lyricsSourceLabel(origin: LyricsOrigin): string {
  switch (origin) {
    case 'genius':
      return 'Genius';
    case 'apple-music':
      return 'Apple Music';
    case 'manual':
      return 'Added by hand';
    default:
      return 'LRCLIB';
  }
}

/**
 * Where to read the stored lyrics at their source. Genius's `/songs/{id}` redirects to the song's page;
 * without an id the link falls back to LRCLIB's search. No Apple id is stored, so an Apple Music origin
 * links to Apple's own search for the song.
 */
export function lyricsSourceUrl(
  origin: LyricsOrigin,
  geniusSongId: number | null | undefined,
  artist: string | null | undefined,
  title: string | null | undefined
): string {
  if (origin === 'genius' && geniusSongId) return `${GENIUS_ORIGIN}/songs/${geniusSongId}`;
  if (origin === 'apple-music') {
    const term = `${artist?.trim() ?? ''} ${title?.trim() ?? ''}`.trim();
    return term
      ? `${APPLE_MUSIC_ORIGIN}/search?term=${encodeURIComponent(term)}`
      : APPLE_MUSIC_ORIGIN;
  }
  return lrclibWebUrl(artist, title);
}
