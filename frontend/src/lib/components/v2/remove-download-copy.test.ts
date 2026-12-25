import { describe, expect, it } from 'vitest';
import {
  affectedDownloadCollections,
  formatAffectedCollections,
  removeDownloadDescription
} from '#lib/components/v2/remove-download-copy.ts';
import {
  FAVOURITES_COLLECTION_ID,
  PICKED_COLLECTION_ID,
  type DownloadLibraryCollection
} from '#lib/native/downloads.ts';

function col(id: string, title: string, songIds: number[]): DownloadLibraryCollection {
  return { id, title, subtitle: '', songIds };
}

describe('affectedDownloadCollections', () => {
  it('excludes the synthetic PICKED_COLLECTION_ID bucket', () => {
    const collections = [
      col(PICKED_COLLECTION_ID, 'Songs', [1, 2]),
      col('album:1', 'In Rainbows', [2])
    ];

    expect(affectedDownloadCollections(1, collections)).toEqual([]);
    expect(affectedDownloadCollections(2, collections)).toEqual(['“In Rainbows”']);
  });

  it('names albums, playlists, and Favourites containing the song in order', () => {
    const collections = [
      col('album:1', 'In Rainbows', [7]),
      col('playlist:4', 'Late Night', [7, 8]),
      col(FAVOURITES_COLLECTION_ID, 'Favourites', [7]),
      col('album:2', 'Kid A', [9])
    ];

    expect(affectedDownloadCollections(7, collections)).toEqual([
      '“In Rainbows”',
      '“Late Night”',
      'Favourites'
    ]);
  });
});

describe('formatAffectedCollections', () => {
  it('formats 0, 1, 2, 3, and 4+ labels with overflow counts past two', () => {
    expect(formatAffectedCollections([])).toBe('');
    expect(formatAffectedCollections(['“In Rainbows”'])).toBe('“In Rainbows”');
    expect(formatAffectedCollections(['“In Rainbows”', 'Favourites'])).toBe(
      '“In Rainbows” and Favourites'
    );
    expect(formatAffectedCollections(['“In Rainbows”', '“Road Trip”', 'Favourites'])).toBe(
      '“In Rainbows”, “Road Trip”, and 1 other download'
    );
    expect(
      formatAffectedCollections(['“In Rainbows”', '“Road Trip”', 'Favourites', '“Workout”'])
    ).toBe('“In Rainbows”, “Road Trip”, and 2 other downloads');
  });
});

describe('removeDownloadDescription', () => {
  const picked = col(PICKED_COLLECTION_ID, 'Songs', [1]);
  const album = col('album:1', 'In Rainbows', [1, 2]);
  const playlist = col('playlist:1', 'Road Trip', [1]);
  const favourites = col(FAVOURITES_COLLECTION_ID, 'Favourites', [1]);

  it('uses neutral phone wording for pending downloads without named collections', () => {
    const copy = removeDownloadDescription({
      songId: 1,
      songTitle: 'Nude',
      state: 'waiting',
      collections: [picked]
    });

    expect(copy).toBe(
      'Removes the pending download of “Nude” from this phone. It stays in your library and requires Wi-Fi to download again.'
    );
  });

  it('names affected collections for pending downloads', () => {
    const copy = removeDownloadDescription({
      songId: 1,
      songTitle: 'Nude',
      state: 'waiting',
      collections: [picked, album]
    });

    expect(copy).toBe(
      'Removes the pending download of “Nude” from “In Rainbows”. It stays in your library and requires Wi-Fi to download again.'
    );
  });

  it('uses neutral phone wording for failed downloads without named collections', () => {
    const copy = removeDownloadDescription({
      songId: 1,
      songTitle: 'Nude',
      state: 'failed',
      collections: [picked]
    });

    expect(copy).toBe(
      'Removes the failed download of “Nude” from this phone. It stays in your library and requires Wi-Fi to download again.'
    );
  });

  it('names affected collections for failed downloads', () => {
    const copy = removeDownloadDescription({
      songId: 1,
      songTitle: 'Nude',
      state: 'failed',
      collections: [album]
    });

    expect(copy).toBe(
      'Removes the failed download of “Nude” from “In Rainbows”. It stays in your library and requires Wi-Fi to download again.'
    );
  });

  it('uses neutral phone wording for ready downloads in named collections', () => {
    const copy = removeDownloadDescription({
      songId: 1,
      songTitle: 'Nude',
      state: 'ready',
      collections: [album, playlist, favourites]
    });

    expect(copy).toBe(
      'Removes “Nude” from “In Rainbows”, “Road Trip”, and 1 other download on this phone. It stays in your library, needs a connection to play, and requires Wi-Fi to download again.'
    );
  });

  it('uses neutral phone wording for ready downloads without named collections', () => {
    const copy = removeDownloadDescription({
      songId: 1,
      songTitle: 'Nude',
      state: 'ready',
      collections: [picked]
    });

    expect(copy).toBe(
      'Removes “Nude” from this phone. It stays in your library, needs a connection to play, and requires Wi-Fi to download again.'
    );
  });

  it('uses neutral phone wording when state is null', () => {
    const copy = removeDownloadDescription({
      songId: 1,
      songTitle: 'Nude',
      state: null,
      collections: []
    });

    expect(copy).toBe(
      'Removes “Nude” from this phone. It stays in your library, needs a connection to play, and requires Wi-Fi to download again.'
    );
  });
});
