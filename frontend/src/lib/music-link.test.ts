import { describe, expect, it } from 'vitest';
import { parseMusicLink } from './music-link';

describe('parseMusicLink', () => {
  it.each([
    'https://open.spotify.com/track/5W3cjX2J3tjhG8zb6u0qHn?si=abc',
    'https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M',
    'https://open.spotify.com/intl-en/track/5W3cjX2J3tjhG8zb6u0qHn',
    'https://spotify.link/abc123',
    'spotify:track:5W3cjX2J3tjhG8zb6u0qHn',
    'spotify:playlist:37i9dQZF1DXcBWIGoYBM5M',
    'https://www.deezer.com/playlist/908622995',
    'https://deezer.com/en/playlist/908622995',
    'https://link.deezer.com/s/31abc',
    'https://dzr.page.link/abc123',
    'https://www.youtube.com/watch?v=dQw4w9WgXcQ',
    'https://music.youtube.com/watch?v=dQw4w9WgXcQ',
    'https://music.youtube.com/playlist?list=PL123',
    'https://youtu.be/dQw4w9WgXcQ?si=xyz',
    '  https://youtu.be/dQw4w9WgXcQ  '
  ])('recognizes %s', (input) => {
    expect(parseMusicLink(input)).toBe(input.trim());
  });

  it.each([
    '',
    '   ',
    'today top hits',
    'spotify playlist',
    'https://example.com/track/123',
    'https://open.spotify.com',
    'https://open.spotify.com/',
    'https://www.youtube.com/',
    'https://www.deezer.com/',
    'ftp://open.spotify.com/track/123',
    'check out https://youtu.be/dQw4w9WgXcQ'
  ])('rejects %s', (input) => {
    expect(parseMusicLink(input)).toBeNull();
  });
});
