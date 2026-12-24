import { describe, expect, it } from 'vitest';
import type { UnusedFile } from '#lib/api-client.ts';
import { deletionSummary, deletionWarning, unusedFileKey, unusedFileName } from './unused-files.ts';

const file: UnusedFile = {
  kind: 'audio',
  id: 7,
  title: 'Song',
  artist: 'Artist',
  fileName: 'abc.flac',
  sizeBytes: 10,
  lastUsedAtUtc: '2026-01-01T00:00:00Z',
  lastOwner: null
};

describe('unused files', () => {
  it('names a file by the last song that had it, else by its file name', () => {
    expect(unusedFileName(file)).toBe('Song — Artist');
    expect(unusedFileName({ ...file, artist: null })).toBe('Song');
    expect(unusedFileName({ ...file, title: null })).toBe('abc.flac');
  });

  it('keeps an audio file and a video with the same id apart', () => {
    expect(unusedFileKey(file)).not.toBe(unusedFileKey({ ...file, kind: 'video' }));
  });

  it('does not carry a selection over to another clip on the same row', () => {
    expect(unusedFileKey(file)).not.toBe(unusedFileKey({ ...file, fileName: 'other.mp4' }));
  });

  it('warns without a size when none is known', () => {
    expect(deletionWarning(3 * 1024 ** 2)).toMatch(/^3\.0 MB will be deleted/);
    expect(deletionWarning(0)).toMatch(/^The selection will be deleted/);
  });

  it('says what was deleted and what stayed', () => {
    expect(deletionSummary({ deleted: 1, deletedBytes: 0, inUse: 0, failed: 0 })).toBe(
      'Deleted 1 file.'
    );
    expect(
      deletionSummary({
        deleted: 2,
        deletedBytes: 3 * 1024 ** 2,
        inUse: 1,
        failed: 2
      })
    ).toBe("Deleted 2 files, 3.0 MB. Kept 1 file now in use again. Couldn't delete 2 files.");
  });
});
