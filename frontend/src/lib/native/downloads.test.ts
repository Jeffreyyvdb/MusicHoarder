import { describe, expect, it } from 'vitest';
import { parseDownloads } from '#lib/native/downloads.ts';

describe('parseDownloads', () => {
  it('parses additive per-song bytes and metadata alongside collection subtitles', () => {
    const lib = parseDownloads({
      songs: [
        {
          id: 1,
          state: 'ready',
          bytes: 32_500_000,
          title: 'Instant Crush',
          artist: 'Daft Punk',
          album: 'Random Access Memories'
        },
        {
          id: 2,
          state: 'failed',
          failure: 'space',
          bytes: 0,
          title: 'Touch',
          artist: 'Daft Punk',
          album: 'Random Access Memories'
        }
      ],
      collections: [
        {
          id: 'album:daft-punk::random-access-memories',
          title: 'Random Access Memories',
          subtitle: 'Daft Punk',
          songIds: [1, 2]
        }
      ],
      bytes: 32_500_000,
      waitsForWifi: true
    });

    expect(lib.bytes).toBe(32_500_000);
    expect(lib.waitsForWifi).toBe(true);
    expect(lib.songs.get(1)).toEqual({
      state: 'ready',
      failure: null,
      bytes: 32_500_000,
      title: 'Instant Crush',
      artist: 'Daft Punk',
      album: 'Random Access Memories'
    });
    expect(lib.songs.get(2)).toEqual({
      state: 'failed',
      failure: 'space',
      bytes: 0,
      title: 'Touch',
      artist: 'Daft Punk',
      album: 'Random Access Memories'
    });
    expect(lib.collections).toEqual([
      {
        id: 'album:daft-punk::random-access-memories',
        title: 'Random Access Memories',
        subtitle: 'Daft Punk',
        songIds: [1, 2]
      }
    ]);
  });

  it('leaves song bytes as null when an older iOS build omits them', () => {
    const lib = parseDownloads({
      songs: [{ id: 7, state: 'ready' }],
      collections: [{ id: 'songs', title: 'Songs', songIds: [7] }],
      bytes: 12_000_000
    });

    expect(lib.songs.get(7)).toEqual({
      state: 'ready',
      failure: null,
      bytes: null,
      title: '',
      artist: '',
      album: ''
    });
    expect(lib.collections[0]).toEqual({
      id: 'songs',
      title: 'Songs',
      subtitle: '',
      songIds: [7]
    });
  });
});
