import { describe, expect, it } from 'vitest';
import { mergeSeededMetadata } from './tag-review-edits.ts';

describe('mergeSeededMetadata', () => {
  it('preserves user-edited fields while updating untouched fields from newly loaded candidate data', () => {
    const existing = {
      title: 'Manual Title Fix',
      artist: 'Old Artist',
      album: 'Old Album',
      albumArtist: 'Old Album Artist',
      year: '1999',
      trackNumber: '3'
    };
    const dirty = {
      title: true as const,
      year: true as const
    };
    const seeded = {
      title: 'Provider Title',
      artist: 'Provider Artist',
      album: 'Provider Album',
      albumArtist: 'Provider Album Artist',
      year: '2024',
      trackNumber: '7'
    };

    expect(mergeSeededMetadata(existing, dirty, seeded)).toEqual({
      title: 'Manual Title Fix',
      artist: 'Provider Artist',
      album: 'Provider Album',
      albumArtist: 'Provider Album Artist',
      year: '1999',
      trackNumber: '7'
    });
  });
});
