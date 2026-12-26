import { afterEach, describe, expect, it, vi } from 'vitest';
import { updateAlbumMetadata, uploadAlbumCover, type ApiSong } from '#lib/api-client.ts';
import {
  AlbumNumericTagError,
  buildUpdateAlbumMetadataPayload,
  formatAlbumSubtitle,
  hasUnsavedAlbumChanges,
  seedAlbumSnapshot
} from './edit-album-sheet-state.ts';

function makeTrack(overrides: Partial<ApiSong> = {}): ApiSong {
  return {
    id: 1,
    sourcePath: '/source/01.flac',
    destinationPath: "/dest/M83/Hurry Up, We're Dreaming/01 Intro.flac",
    fileName: '01 Intro.flac',
    extension: '.flac',
    fileSizeBytes: 20_000_000,
    artist: 'M83',
    albumArtist: 'M83',
    album: "Hurry Up, We're Dreaming",
    title: 'Intro',
    year: 2011,
    trackNumber: 1,
    genre: 'Synthpop',
    durationSeconds: 262,
    bitRate: 980,
    enrichmentStatus: 'Matched',
    libraryBuildStatus: 'Done',
    isBuilt: true,
    hasCoverArt: true,
    coverVersion: 'v1',
    ...overrides
  };
}

afterEach(() => {
  vi.restoreAllMocks();
});

describe('album edit API helpers', () => {
  it('updateAlbumMetadata sends PATCH /api/albums/metadata with sparse JSON body', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          updatedCount: 2,
          songs: [
            {
              id: 1,
              fileName: '01 Intro.flac',
              title: 'Intro',
              artist: 'M83',
              albumArtist: 'M83',
              album: 'New Album',
              year: 2012,
              trackNumber: 1,
              discNumber: 1,
              genre: 'Ambient',
              enrichmentStatus: 2,
              libraryBuildStatus: 0,
              isManuallyApproved: true,
              hasCoverArt: true,
              coverVersion: 'v1'
            }
          ]
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    );

    const res = await updateAlbumMetadata({
      songIds: [1, 2],
      album: 'New Album',
      year: 2012
    });

    expect(res.updatedCount).toBe(2);
    expect(fetchSpy).toHaveBeenCalledOnce();
    const [url, init] = fetchSpy.mock.calls[0];
    expect(String(url)).toContain('/api/albums/metadata');
    expect(init?.method).toBe('PATCH');
    expect(init?.body).toBe(JSON.stringify({ songIds: [1, 2], album: 'New Album', year: 2012 }));
  });

  it('uploadAlbumCover sends PUT /api/albums/cover with FormData containing songIds and file', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          foldersUpdated: 2,
          contentType: 'image/png',
          songs: [
            { id: 1, hasCoverArt: true, coverVersion: 'v2' },
            { id: 2, hasCoverArt: true, coverVersion: 'v2' }
          ]
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    );

    const file = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47])], 'cover.png', {
      type: 'image/png'
    });
    const res = await uploadAlbumCover([1, 2], file);

    expect(res.foldersUpdated).toBe(2);
    expect(res.songs).toHaveLength(2);
    expect(fetchSpy).toHaveBeenCalledOnce();
    const [url, init] = fetchSpy.mock.calls[0];
    expect(String(url)).toContain('/api/albums/cover');
    expect(init?.method).toBe('PUT');
    expect(init?.body).toBeInstanceOf(FormData);
    const form = init?.body as FormData;
    expect(form.get('songIds')).toBe('1,2');
    expect(form.get('file')).toBeInstanceOf(File);
  });
});

describe('edit-album-sheet state & snapshot logic', () => {
  it('pre-populates shared values and flags mixed fields when tracks disagree', () => {
    const t1 = makeTrack({
      id: 10,
      artist: 'M83 feat. Zola Jesus',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      year: 2011,
      genre: 'Ambient'
    });
    const t2 = makeTrack({
      id: 11,
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      year: 2011,
      genre: 'Synthpop'
    });

    const snapshot = seedAlbumSnapshot([t1, t2]);

    expect(snapshot.songIds).toEqual([10, 11]);
    expect(snapshot.coverSongId).toBe(10);
    expect(snapshot.trackCount).toBe(2);
    expect(snapshot.hasDestination).toBe(true);
    expect(snapshot.values).toEqual({
      album: "Hurry Up, We're Dreaming",
      albumArtist: 'M83',
      artist: '',
      year: '2011',
      totalDiscs: '',
      genre: '',
      label: '',
      catalogNumber: '',
      releaseDate: '',
      albumArtistSort: '',
      isCompilation: null
    });
    expect(snapshot.mixed).toEqual({
      album: false,
      albumArtist: false,
      artist: true,
      year: false,
      totalDiscs: false,
      genre: true,
      label: false,
      catalogNumber: false,
      releaseDate: false,
      albumArtistSort: false,
      isCompilation: false
    });
    expect(hasUnsavedAlbumChanges(snapshot.values, snapshot.baseline)).toBe(false);
  });

  it('omits untouched fields (including mixed fields) from the PATCH payload', () => {
    const t1 = makeTrack({ id: 1, genre: 'Ambient', year: 2010 });
    const t2 = makeTrack({ id: 2, genre: 'Synthpop', year: 2011 });
    const snapshot = seedAlbumSnapshot([t1, t2]);

    const edited = { ...snapshot.values, album: 'Fixed Album Title' };
    expect(hasUnsavedAlbumChanges(edited, snapshot.baseline)).toBe(true);

    const payload = buildUpdateAlbumMetadataPayload(snapshot.songIds, edited, snapshot.baseline);
    expect(payload).toEqual({
      songIds: [1, 2],
      album: 'Fixed Album Title'
    });
  });

  it('sends clearYear when a shared year is cleared', () => {
    const t1 = makeTrack({ id: 1, year: 2011 });
    const t2 = makeTrack({ id: 2, year: 2011 });
    const snapshot = seedAlbumSnapshot([t1, t2]);

    const edited = { ...snapshot.values, year: '' };
    const payload = buildUpdateAlbumMetadataPayload(snapshot.songIds, edited, snapshot.baseline);

    expect(payload).toEqual({
      songIds: [1, 2],
      clearYear: true
    });
  });

  it('sends year when a mixed year is explicitly set to a new value', () => {
    const t1 = makeTrack({ id: 1, year: 2010 });
    const t2 = makeTrack({ id: 2, year: 2011 });
    const snapshot = seedAlbumSnapshot([t1, t2]);

    const edited = { ...snapshot.values, year: '2012' };
    const payload = buildUpdateAlbumMetadataPayload(snapshot.songIds, edited, snapshot.baseline);

    expect(payload).toEqual({
      songIds: [1, 2],
      year: 2012
    });
  });

  it('throws AlbumNumericTagError for invalid year input', () => {
    const t1 = makeTrack({ id: 1, year: 2011 });
    const snapshot = seedAlbumSnapshot([t1]);

    const edited = { ...snapshot.values, year: 'not-a-year' };
    expect(() =>
      buildUpdateAlbumMetadataPayload(snapshot.songIds, edited, snapshot.baseline)
    ).toThrow(AlbumNumericTagError);

    const zero = { ...snapshot.values, year: '0' };
    expect(() =>
      buildUpdateAlbumMetadataPayload(snapshot.songIds, zero, snapshot.baseline)
    ).toThrow(AlbumNumericTagError);
  });

  it('preserves mixed extended album fields when untouched and sends modified extended fields & clearTotalDiscs', () => {
    const t1 = {
      ...makeTrack({ id: 1, label: 'Parlophone', releaseDate: '2000-10-02', totalDiscs: 2 }),
      catalogNumber: 'CDKIDA 1',
      albumArtistSort: 'Radiohead',
      isCompilation: true
    };
    const t2 = {
      ...makeTrack({ id: 2, label: 'Capitol', releaseDate: '2000-10-02', totalDiscs: 2 }),
      catalogNumber: 'CDKIDA 2',
      albumArtistSort: 'Radiohead',
      isCompilation: false
    };

    const snapshot = seedAlbumSnapshot([t1, t2]);
    expect(snapshot.mixed.label).toBe(true);
    expect(snapshot.mixed.catalogNumber).toBe(true);
    expect(snapshot.mixed.isCompilation).toBe(true);
    expect(snapshot.values.isCompilation).toBeNull();
    expect(snapshot.values.releaseDate).toBe('2000-10-02');
    expect(snapshot.values.totalDiscs).toBe('2');

    // Clear shared totalDiscs and set albumArtistSort; untouched mixed label/catalogNumber/isCompilation omitted
    const edited = {
      ...snapshot.values,
      totalDiscs: '',
      albumArtistSort: 'Radiohead (UK)'
    };
    const payload = buildUpdateAlbumMetadataPayload(snapshot.songIds, edited, snapshot.baseline);
    expect(payload).toEqual({
      songIds: [1, 2],
      albumArtistSort: 'Radiohead (UK)',
      clearTotalDiscs: true
    });

    // Explicitly toggling mixed compilation sends isCompilation
    const compPayload = buildUpdateAlbumMetadataPayload(
      snapshot.songIds,
      { ...snapshot.values, isCompilation: true },
      snapshot.baseline
    );
    expect(compPayload).toEqual({
      songIds: [1, 2],
      isCompilation: true
    });
  });

  it('throws AlbumNumericTagError for invalid totalDiscs input', () => {
    const snapshot = seedAlbumSnapshot([makeTrack({ id: 1, totalDiscs: 2 })]);
    expect(() =>
      buildUpdateAlbumMetadataPayload(
        snapshot.songIds,
        { ...snapshot.values, totalDiscs: '0' },
        snapshot.baseline
      )
    ).toThrow(AlbumNumericTagError);
  });

  it('formats album subtitle with track count', () => {
    expect(formatAlbumSubtitle('Discovery', 'Daft Punk', 14)).toBe(
      'Discovery · Daft Punk · 14 tracks'
    );
    expect(formatAlbumSubtitle('Single', 'Artist', 1)).toBe('Single · Artist · 1 track');
  });
});
