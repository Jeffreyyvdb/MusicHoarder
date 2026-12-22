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

  it('falls back to Favourites or collection id when title is blank', () => {
    const collections = [col(FAVOURITES_COLLECTION_ID, '   ', [3]), col('album:fallback', '', [3])];

    expect(affectedDownloadCollections(3, collections)).toEqual(['Favourites', '“album:fallback”']);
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
  it('names a single affected collection and notes library retention, connection, and Wi-Fi', () => {
    const text = removeDownloadDescription({
      songId: 10,
      songTitle: 'Reckoner',
      state: 'ready',
      collections: [col('album:1', 'In Rainbows', [10])]
    });

    expect(text).toBe(
      'Removes “Reckoner” from “In Rainbows” on this iPhone. It stays in your library, needs a connection to play, and requires Wi-Fi to download again.'
    );
  });

  it('names two collections and summarizes overflow when more than two match', () => {
    const twoText = removeDownloadDescription({
      songId: 10,
      songTitle: 'Reckoner',
      state: 'ready',
      collections: [
        col('album:1', 'In Rainbows', [10]),
        col(FAVOURITES_COLLECTION_ID, 'Favourites', [10])
      ]
    });
    expect(twoText).toContain('from “In Rainbows” and Favourites on this iPhone');
    expect(twoText).toContain('requires Wi-Fi to download again');

    const fourText = removeDownloadDescription({
      songId: 10,
      songTitle: 'Reckoner',
      state: 'ready',
      collections: [
        col('album:1', 'In Rainbows', [10]),
        col('playlist:1', 'Road Trip', [10]),
        col(FAVOURITES_COLLECTION_ID, 'Favourites', [10]),
        col('playlist:2', 'Chill', [10]),
        col(PICKED_COLLECTION_ID, 'Songs', [10])
      ]
    });
    expect(fourText).toContain('from “In Rainbows”, “Road Trip”, and 2 other downloads');
    expect(fourText).not.toContain('“Songs”');
  });

  it('uses individual-download copy when only in PICKED_COLLECTION_ID', () => {
    const text = removeDownloadDescription({
      songId: 10,
      songTitle: 'Reckoner',
      state: 'ready',
      collections: [col(PICKED_COLLECTION_ID, 'Songs', [10])]
    });

    expect(text).toBe(
      'Removes “Reckoner” from this iPhone. It stays in your library, needs a connection to play, and requires Wi-Fi to download again.'
    );
    expect(text).not.toContain('Songs');
  });

  it('explains pending and failed download removal with affected collections', () => {
    const collections = [col('album:1', 'In Rainbows', [10]), col('playlist:1', 'Road Trip', [10])];

    const waitingText = removeDownloadDescription({
      songId: 10,
      songTitle: 'Reckoner',
      state: 'waiting',
      collections
    });
    expect(waitingText).toBe(
      'Removes the pending download of “Reckoner” from “In Rainbows” and “Road Trip”. It stays in your library and requires Wi-Fi to download again.'
    );

    const failedText = removeDownloadDescription({
      songId: 10,
      songTitle: 'Reckoner',
      state: 'failed',
      collections
    });
    expect(failedText).toBe(
      'Removes the failed download of “Reckoner” from “In Rainbows” and “Road Trip”. It stays in your library and requires Wi-Fi to download again.'
    );

    const waitingPickedText = removeDownloadDescription({
      songId: 10,
      songTitle: 'Reckoner',
      state: 'waiting',
      collections: [col(PICKED_COLLECTION_ID, 'Songs', [10])]
    });
    expect(waitingPickedText).toBe(
      'Removes the pending download of “Reckoner” from this iPhone. It stays in your library and requires Wi-Fi to download again.'
    );
  });
});
