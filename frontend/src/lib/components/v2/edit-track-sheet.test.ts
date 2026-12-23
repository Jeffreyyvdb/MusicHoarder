import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { updateSongMetadata, uploadSongCover, type ApiSong } from '#lib/api-client.ts';
import {
  buildUpdateMetadataPayload,
  formatTrackSubtitle,
  hasUnsavedTagChanges,
  mergeHydratedDetail,
  seedTrackSnapshot,
  type TagField
} from './edit-track-sheet-state.ts';

const mockUser = {
  current: {
    id: 'u1',
    email: 'owner@example.com',
    role: 'Admin',
    isAdmin: true,
    capabilities: []
  } as Record<string, unknown>
};

const mockSongsState = {
  songs: [] as ApiSong[],
  songsById: new Map<number, ApiSong>(),
  isLoading: false,
  hasLoaded: true,
  loaded: true,
  error: null as string | null,
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  applySongPatch: vi.fn(),
  likedAtOf: vi.fn(() => null)
};

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/track/42'),
    data: {
      get user() {
        return mockUser.current;
      }
    }
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));

const { default: TrackTimelineV2 } = await import('./TrackTimelineV2.svelte');
const { default: EditTrackSheet } = await import('./EditTrackSheet.svelte');

function makeSong(): ApiSong {
  return {
    id: 42,
    sourcePath: '/source/02 Midnight City.flac',
    destinationPath: "/dest/M83/Hurry Up, We're Dreaming/02 Midnight City.flac",
    fileName: '02 Midnight City.flac',
    extension: '.flac',
    fileSizeBytes: 24_000_000,
    artist: 'M83',
    albumArtist: 'M83',
    album: "Hurry Up, We're Dreaming",
    title: 'Midnight City',
    year: 2011,
    trackNumber: 2,
    genre: 'Synthpop',
    durationSeconds: 243,
    bitRate: 982,
    enrichmentStatus: 'Matched',
    libraryBuildStatus: 'Done',
    isBuilt: true,
    hasCoverArt: true,
    coverVersion: 'v1'
  };
}

beforeEach(() => {
  const song = makeSong();
  mockSongsState.songs = [song];
  mockSongsState.songsById = new Map([[song.id, song]]);
  mockSongsState.loaded = true;
  mockSongsState.hasLoaded = true;
  mockSongsState.error = null;
  mockUser.current = {
    id: 'u1',
    email: 'owner@example.com',
    role: 'Admin',
    isAdmin: true,
    capabilities: []
  };
});

afterEach(() => {
  vi.restoreAllMocks();
});

describe('track edit API helpers', () => {
  it('updateSongMetadata sends PATCH /songs/{id}/metadata with JSON body', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          id: 42,
          fileName: '02 Midnight City.flac',
          title: 'Midnight City',
          artist: 'M83',
          albumArtist: 'M83',
          album: "Hurry Up, We're Dreaming",
          year: 2011,
          trackNumber: 2,
          discNumber: 1,
          genre: 'Synthpop',
          enrichmentStatus: 2,
          libraryBuildStatus: 0,
          isManuallyApproved: true,
          hasCoverArt: true,
          coverVersion: 'v1'
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    );

    const res = await updateSongMetadata(42, {
      album: "Hurry Up, We're Dreaming",
      year: 2011
    });

    expect(res.isManuallyApproved).toBe(true);
    expect(fetchSpy).toHaveBeenCalledOnce();
    const [url, init] = fetchSpy.mock.calls[0];
    expect(String(url)).toContain('/songs/42/metadata');
    expect(init?.method).toBe('PATCH');
    expect(init?.body).toBe(JSON.stringify({ album: "Hurry Up, We're Dreaming", year: 2011 }));
  });

  it('updateSongMetadata sends explicit clear flags in PATCH JSON body', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          id: 42,
          fileName: '02 Midnight City.flac',
          title: 'Midnight City',
          artist: 'M83',
          albumArtist: 'M83',
          album: "Hurry Up, We're Dreaming",
          year: null,
          trackNumber: null,
          discNumber: null,
          genre: 'Synthpop',
          enrichmentStatus: 2,
          libraryBuildStatus: 0,
          isManuallyApproved: true,
          hasCoverArt: true,
          coverVersion: 'v1'
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    );

    const res = await updateSongMetadata(42, {
      title: 'Midnight City',
      clearYear: true,
      clearTrackNumber: true,
      clearDiscNumber: true
    });

    expect(res.year).toBeNull();
    expect(res.trackNumber).toBeNull();
    expect(res.discNumber).toBeNull();
    const [, init] = fetchSpy.mock.calls[0];
    expect(init?.body).toBe(
      JSON.stringify({
        title: 'Midnight City',
        clearYear: true,
        clearTrackNumber: true,
        clearDiscNumber: true
      })
    );
  });

  it('uploadSongCover sends PUT /songs/{id}/cover with FormData', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          id: 42,
          hasCoverArt: true,
          coverUpdatedAtUtc: '2026-12-22T00:00:00Z',
          coverVersion: 'v2',
          contentType: 'image/png'
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    );

    const file = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47])], 'cover.png', {
      type: 'image/png'
    });
    const res = await uploadSongCover(42, file);

    expect(res.coverVersion).toBe('v2');
    expect(fetchSpy).toHaveBeenCalledOnce();
    const [url, init] = fetchSpy.mock.calls[0];
    expect(String(url)).toContain('/songs/42/cover');
    expect(init?.method).toBe('PUT');
    expect(init?.body).toBeInstanceOf(FormData);
    expect(init?.headers).toBeUndefined();
  });
});

describe('TrackTimelineV2 Edit tags owner visibility', () => {
  it('shows Edit tags button for library owners', () => {
    const { body } = render(TrackTimelineV2, { props: { songId: 42 } });
    expect(body).toContain('Edit tags');
  });

  it('hides Edit tags button for non-owners', () => {
    mockUser.current = {
      id: 'u2',
      email: 'member@example.com',
      role: 'Member',
      isAdmin: false,
      capabilities: []
    };
    const { body } = render(TrackTimelineV2, { props: { songId: 42 } });
    expect(body).not.toContain('Edit tags');
  });
});

describe('EditTrackSheet rendering', () => {
  it('renders without error when closed', () => {
    const { body } = render(EditTrackSheet, {
      props: { open: false, songId: 42 }
    });
    expect(body).toBeTypeOf('string');
  });

  it('supports nested mode without error when closed', () => {
    const { body } = render(EditTrackSheet, {
      props: { open: false, songId: 42, nested: true }
    });
    expect(body).toBeTypeOf('string');
  });
});

describe('edit-track-sheet state & snapshot logic', () => {
  it('snapshots initial songId and metadata independently of later prop/store changes', () => {
    const song = makeSong();
    const snapshot = seedTrackSnapshot(42, song, { discNumber: 1 });

    expect(snapshot.songId).toBe(42);
    expect(snapshot.values).toEqual({
      title: 'Midnight City',
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      year: '2011',
      trackNumber: '2',
      discNumber: '1',
      genre: 'Synthpop'
    });
    expect(snapshot.baseline).toEqual(snapshot.values);
    expect(snapshot.hadNumericValue).toEqual({
      year: true,
      trackNumber: true,
      discNumber: true
    });
    expect(snapshot.snapshotTitle).toBe('Midnight City');
    expect(snapshot.snapshotArtist).toBe('M83');
    expect(hasUnsavedTagChanges(snapshot.values, snapshot.baseline)).toBe(false);

    // Mutating the source song afterwards does not affect the snapshot.
    song.title = 'Reunion';
    song.year = 2012;
    expect(snapshot.values.title).toBe('Midnight City');
    expect(snapshot.values.year).toBe('2011');
  });

  it('respects explicitly cleared null numeric values in storeSong over stale initial props', () => {
    const song = makeSong();
    song.year = null;
    song.trackNumber = null;
    song.discNumber = null;

    const snapshot = seedTrackSnapshot(42, song, {
      year: 2011,
      trackNumber: 2,
      discNumber: 1
    });

    expect(snapshot.values.year).toBe('');
    expect(snapshot.values.trackNumber).toBe('');
    expect(snapshot.values.discNumber).toBe('');
    expect(snapshot.hadNumericValue).toEqual({
      year: false,
      trackNumber: false,
      discNumber: false
    });
  });

  it('merges hydrated detail only into clean fields while preserving dirty user keystrokes', () => {
    const song = makeSong();
    const snapshot = seedTrackSnapshot(42, song, {});
    const dirtyFields = new Set<TagField>(['title', 'genre']);
    const editedValues = {
      ...snapshot.values,
      title: 'Midnight City (Remastered)',
      genre: 'Dream Pop'
    };

    const merged = mergeHydratedDetail(
      editedValues,
      snapshot.baseline,
      dirtyFields,
      snapshot.hadNumericValue,
      {
        current: {
          title: 'Midnight City',
          artist: 'M83',
          albumArtist: 'M83',
          album: "Hurry Up, We're Dreaming (Deluxe)",
          year: 2011,
          trackNumber: 2,
          discNumber: 2,
          genre: 'Electronic'
        },
        destinationPath: song.destinationPath
      },
      snapshot.snapshotTitle,
      snapshot.snapshotArtist
    );

    // Dirty fields keep user edits and original baseline.
    expect(merged.values.title).toBe('Midnight City (Remastered)');
    expect(merged.baseline.title).toBe('Midnight City');
    expect(merged.values.genre).toBe('Dream Pop');
    expect(merged.baseline.genre).toBe('Synthpop');

    // Clean fields populate from hydration and update baseline so they are not marked dirty.
    expect(merged.values.discNumber).toBe('2');
    expect(merged.baseline.discNumber).toBe('2');
    expect(merged.values.album).toBe("Hurry Up, We're Dreaming (Deluxe)");
    expect(merged.baseline.album).toBe("Hurry Up, We're Dreaming (Deluxe)");
    expect(merged.hadNumericValue.discNumber).toBe(true);
    expect(hasUnsavedTagChanges(merged.values, merged.baseline)).toBe(true);
  });

  it('detects unsaved changes across all 8 fields and clears dirty status when reverted to baseline', () => {
    const snapshot = seedTrackSnapshot(42, makeSong(), { discNumber: 1 });
    expect(hasUnsavedTagChanges(snapshot.values, snapshot.baseline)).toBe(false);

    const modified = { ...snapshot.values, year: '' };
    expect(hasUnsavedTagChanges(modified, snapshot.baseline)).toBe(true);

    const reverted = { ...modified, year: '2011' };
    expect(hasUnsavedTagChanges(reverted, snapshot.baseline)).toBe(false);
  });

  it('sends explicit clear flags only when previously populated numeric fields are cleared', () => {
    const payload = buildUpdateMetadataPayload(
      {
        title: 'Midnight City',
        artist: 'M83',
        albumArtist: 'M83',
        album: "Hurry Up, We're Dreaming",
        year: '',
        trackNumber: '2',
        discNumber: '   ',
        genre: 'Synthpop'
      },
      { year: true, trackNumber: true, discNumber: true }
    );

    expect(payload).toEqual({
      title: 'Midnight City',
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      genre: 'Synthpop',
      clearYear: true,
      trackNumber: 2,
      clearDiscNumber: true
    });
    expect(payload.year).toBeUndefined();
    expect(payload.clearTrackNumber).toBeUndefined();
    expect(payload.discNumber).toBeUndefined();
  });

  it('omits clear flags when numeric fields were already empty', () => {
    const payload = buildUpdateMetadataPayload(
      {
        title: 'Midnight City',
        artist: 'M83',
        albumArtist: '',
        album: '',
        year: '',
        trackNumber: '',
        discNumber: '',
        genre: ''
      },
      { year: false, trackNumber: false, discNumber: false }
    );

    expect(payload.year).toBeUndefined();
    expect(payload.clearYear).toBeUndefined();
    expect(payload.trackNumber).toBeUndefined();
    expect(payload.clearTrackNumber).toBeUndefined();
    expect(payload.discNumber).toBeUndefined();
    expect(payload.clearDiscNumber).toBeUndefined();
  });

  it('rejects non-positive or non-numeric values for Year, Track #, and Disc #', () => {
    const base = seedTrackSnapshot(42, makeSong(), { discNumber: 1 });
    expect(() =>
      buildUpdateMetadataPayload({ ...base.values, year: '0' }, base.hadNumericValue)
    ).toThrow('Year must be a positive whole number.');
    expect(() =>
      buildUpdateMetadataPayload({ ...base.values, trackNumber: '-2' }, base.hadNumericValue)
    ).toThrow('Track # must be a positive whole number.');
    expect(() =>
      buildUpdateMetadataPayload({ ...base.values, discNumber: 'abc' }, base.hadNumericValue)
    ).toThrow('Disc # must be a positive whole number.');
    expect(() =>
      buildUpdateMetadataPayload({ ...base.values, trackNumber: '-2' }, base.hadNumericValue)
    ).toThrow(expect.objectContaining({ field: 'trackNumber' }));
  });

  it('formats the snapshotted drawer header subtitle cleanly', () => {
    expect(formatTrackSubtitle('Midnight City', 'M83', '02 Midnight City.flac')).toBe(
      'Midnight City · M83'
    );
    expect(formatTrackSubtitle('', 'M83', '02 Midnight City.flac')).toBe(
      '02 Midnight City.flac · M83'
    );
    expect(formatTrackSubtitle('Midnight City', '', '02 Midnight City.flac')).toBe('Midnight City');
  });
});
