import { describe, expect, it } from 'vitest';
import type { UpdateSongMetadataResponse } from '#lib/api-client.ts';
import {
  ACCEPTED_COVER_MIME_TYPES,
  COVER_ACCEPT_ATTR,
  MAX_COVER_BYTES,
  parsePositiveIntTag,
  toSongMetadataPatch,
  validateCoverFile
} from './metadata-edit-helpers.ts';

describe('metadata-edit-helpers', () => {
  it('exposes consistent 10 MB limit and accepted MIME types', () => {
    expect(MAX_COVER_BYTES).toBe(10 * 1024 * 1024);
    expect(COVER_ACCEPT_ATTR).toBe('image/jpeg,image/png,image/webp,image/gif,image/bmp');
    expect([...ACCEPTED_COVER_MIME_TYPES]).toEqual(COVER_ACCEPT_ATTR.split(','));
  });

  it('validates cover file size and MIME type', () => {
    expect(validateCoverFile({ size: 1024, type: 'image/png' })).toBeNull();
    expect(validateCoverFile({ size: MAX_COVER_BYTES, type: 'IMAGE/JPEG' })).toBeNull();
    expect(validateCoverFile({ size: 1024, type: '' })).toBeNull();

    expect(validateCoverFile({ size: MAX_COVER_BYTES + 1, type: 'image/png' })).toBe(
      'Cover image must be 10 MB or smaller.'
    );
    expect(validateCoverFile({ size: 1024, type: 'image/svg+xml' })).toBe(
      'Upload a JPG, PNG, WebP, GIF, or BMP image.'
    );
  });

  it('maps UpdateSongMetadataResponse to the 11-field ApiSong store patch', () => {
    const response: UpdateSongMetadataResponse = {
      id: 42,
      fileName: '01 Intro.flac',
      title: 'Intro',
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      year: 2011,
      trackNumber: 1,
      discNumber: undefined,
      genre: 'Synthpop',
      enrichmentStatus: 2,
      libraryBuildStatus: 0,
      isManuallyApproved: true,
      hasCoverArt: true,
      coverVersion: 'v3'
    };

    expect(toSongMetadataPatch(response)).toEqual({
      title: 'Intro',
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      year: 2011,
      trackNumber: 1,
      discNumber: null,
      genre: 'Synthpop',
      libraryBuildStatus: 0,
      hasCoverArt: true,
      coverVersion: 'v3'
    });
  });

  it('parses positive whole numbers and delegates invalid input to createError', () => {
    expect(parsePositiveIntTag('', () => new Error('bad'))).toBeUndefined();
    expect(parsePositiveIntTag('   ', () => new Error('bad'))).toBeUndefined();
    expect(parsePositiveIntTag(' 2011 ', () => new Error('bad'))).toBe(2011);

    expect(() => parsePositiveIntTag('0', () => new Error('zero'))).toThrow('zero');
    expect(() => parsePositiveIntTag('-5', () => new Error('neg'))).toThrow('neg');
    expect(() => parsePositiveIntTag('12.5', () => new Error('float'))).toThrow('float');
    expect(() => parsePositiveIntTag('abc', () => new Error('nan'))).toThrow('nan');
  });
});
