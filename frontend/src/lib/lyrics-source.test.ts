import { describe, expect, it } from 'vitest';
import { lyricsSourceUrl, parseLyricsOrigin } from '#lib/lyrics-source.ts';

describe('lyrics source', () => {
  it("reads the API's enum name, defaulting to LRCLIB", () => {
    expect(parseLyricsOrigin('Genius')).toBe('genius');
    expect(parseLyricsOrigin('Lrclib')).toBe('lrclib');
    expect(parseLyricsOrigin('AppleMusic')).toBe('apple-music');
    expect(parseLyricsOrigin('Manual')).toBe('manual');
    expect(parseLyricsOrigin(undefined)).toBe('lrclib');
    expect(parseLyricsOrigin('something else')).toBe('lrclib');
  });

  it('links a Genius origin to its song page', () => {
    expect(lyricsSourceUrl('genius', 14584110, 'JoeyAK', 'MANNSCHAFT')).toBe(
      'https://genius.com/songs/14584110'
    );
  });

  it('falls back to LRCLIB when a Genius origin has no id', () => {
    expect(lyricsSourceUrl('genius', null, 'A', 'B')).toBe('https://lrclib.net/search/A%20B');
  });

  it("links an Apple Music origin to Apple's search for the song", () => {
    expect(lyricsSourceUrl('apple-music', null, 'Sade', 'Kiss of Life')).toBe(
      'https://music.apple.com/search?term=Sade%20Kiss%20of%20Life'
    );
    expect(lyricsSourceUrl('apple-music', null, null, null)).toBe('https://music.apple.com');
  });
});
