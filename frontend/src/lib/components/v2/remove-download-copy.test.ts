import { describe, expect, it } from 'vitest';
import {
  affectedDownloadCollections,
  formatAffectedCollections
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
