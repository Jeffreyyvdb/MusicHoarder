import { describe, expect, it } from 'vitest';
import type { AlbumSummary, ApiSong, LibraryPlaylist } from '#lib/api-client.ts';
import { buildDownloadCollectionRows } from '#lib/components/settings/downloads-list.ts';
import type { DownloadLibrary } from '#lib/native/downloads.ts';

function makeSong(id: number, fileSizeBytes: number): ApiSong {
  return {
    id,
    fileName: `${id}.flac`,
    extension: '.flac',
    fileSizeBytes,
    title: `Song ${id}`,
    artist: 'Artist',
    albumArtist: 'Artist',
    album: 'Album',
    durationSeconds: 200
  } as ApiSong;
}

describe('buildDownloadCollectionRows', () => {
  it('sorts collections largest first with kind labels, hrefs, and active transfer details', () => {
    const s1 = makeSong(1, 20_000_000);
    const s2 = makeSong(2, 30_000_000);
    const s3 = makeSong(3, 100_000_000);
    const s4 = makeSong(4, 10_000_000);

    const library: DownloadLibrary = {
      songs: new Map([
        [1, { state: 'ready', failure: null, bytes: 20_000_000, title: '', artist: '', album: '' }],
        [2, { state: 'waiting', failure: null, bytes: 0, title: '', artist: '', album: '' }],
        [
          3,
          { state: 'ready', failure: null, bytes: 100_000_000, title: '', artist: '', album: '' }
        ],
        [4, { state: 'failed', failure: 'network', bytes: 0, title: '', artist: '', album: '' }]
      ]),
      collections: [
        { id: 'songs', title: 'Songs', subtitle: '', songIds: [1] },
        { id: 'album:artist::big', title: 'Big Album', subtitle: 'Artist', songIds: [3] },
        { id: 'playlist:42', title: 'Late Night Drive', subtitle: 'Playlist', songIds: [1, 2, 4] },
        { id: 'favourites', title: 'Favourites', subtitle: '', songIds: [1, 3] }
      ],
      bytes: 120_000_000,
      waitsForWifi: true
    };

    const albums = [
      {
        key: 'artist::big',
        title: 'Big Album',
        artist: 'Artist',
        coverUrl: '/covers/big.jpg',
        songs: [s3]
      }
    ] as unknown as AlbumSummary[];

    const playlists = [
      { id: 42, name: 'Late Night Drive', songIds: [1, 2, 4] }
    ] as LibraryPlaylist[];

    const rows = buildDownloadCollectionRows({
      library,
      albums,
      playlists,
      songsById: new Map([
        [1, s1],
        [2, s2],
        [3, s3],
        [4, s4]
      ]),
      estimateSongBytes: (song) => song.fileSizeBytes
    });

    expect(rows.map((r) => [r.id, r.bytes])).toEqual([
      ['favourites', 120_000_000],
      ['album:artist::big', 100_000_000],
      ['songs', 20_000_000],
      ['playlist:42', 20_000_000]
    ]);

    expect(rows[0]).toMatchObject({
      title: 'Favourites',
      subtitle: 'Favourites · 2 songs',
      href: '/tracks?f=mh-liked'
    });
    expect(rows[1]).toMatchObject({
      title: 'Big Album',
      subtitle: 'Album · 1 song',
      href: '/library?album=artist%3A%3Abig',
      coverUrl: '/covers/big.jpg'
    });
    expect(rows[2]).toMatchObject({
      title: 'Downloaded Songs',
      subtitle: '1 individual song',
      href: '/tracks?f=downloaded'
    });
    expect(rows[3]).toMatchObject({
      title: 'Late Night Drive',
      subtitle: 'Playlist · 3 songs · 1 waiting for Wi-Fi · 1 failed',
      href: '/playlists/42'
    });
  });

  it('falls back to estimated song bytes when an older iOS build omits per-song bytes', () => {
    const s1 = makeSong(1, 45_000_000);
    const library: DownloadLibrary = {
      songs: new Map([
        [1, { state: 'ready', failure: null, bytes: null, title: '', artist: '', album: '' }]
      ]),
      collections: [{ id: 'album:k', title: 'Legacy', subtitle: 'Artist', songIds: [1] }],
      bytes: 45_000_000,
      waitsForWifi: false
    };

    const rows = buildDownloadCollectionRows({
      library,
      albums: [],
      playlists: [],
      songsById: new Map([[1, s1]]),
      estimateSongBytes: (song) => song.fileSizeBytes
    });

    expect(rows[0].bytes).toBe(45_000_000);
  });
});
