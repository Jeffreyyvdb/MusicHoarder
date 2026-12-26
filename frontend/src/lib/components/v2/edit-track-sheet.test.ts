import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import {
  updateSongLyrics,
  updateSongMetadata,
  uploadSongCover,
  type ApiSong
} from '#lib/api-client.ts';
import {
  buildTrackEditInitial,
  buildUpdateLyricsPayload,
  buildUpdateMetadataPayload,
  createEmptyLyricsValues,
  createEmptyTagValues,
  defaultLyricsMode,
  hasAnyUnsavedTrackChanges,
  hasUnsavedLyricsChanges,
  hasUnsavedTagChanges,
  mergeHydratedDetail,
  mergeHydratedLyrics,
  seedLyricsValues,
  seedTrackSnapshot,
  type LyricsField,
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

const EMPTY_TAGS = createEmptyTagValues();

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

  it('updateSongLyrics sends PUT /api/songs/{id}/lyrics with JSON body', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          id: 42,
          lyricsStatus: 'Fetched',
          isInstrumental: false,
          synced: '[00:15.00] Everything in its right place',
          plain: 'Everything in its right place',
          libraryBuildStatus: 0,
          retagQueued: true
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    );

    const res = await updateSongLyrics(42, {
      syncedLyrics: '[00:15.00] Everything in its right place',
      plainLyrics: 'Everything in its right place',
      isInstrumental: false
    });

    expect(res.lyricsStatus).toBe('Fetched');
    expect(res.retagQueued).toBe(true);
    expect(fetchSpy).toHaveBeenCalledOnce();
    const [url, init] = fetchSpy.mock.calls[0];
    expect(String(url)).toContain('/api/songs/42/lyrics');
    expect(init?.method).toBe('PUT');
    expect(init?.body).toBe(
      JSON.stringify({
        syncedLyrics: '[00:15.00] Everything in its right place',
        plainLyrics: 'Everything in its right place',
        isInstrumental: false
      })
    );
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

describe('edit-track-sheet state & snapshot logic', () => {
  it('builds TrackEditInitial from ApiSong and prefers detail current discNumber and genre', () => {
    const song = makeSong();

    expect(buildTrackEditInitial(song)).toEqual({
      title: 'Midnight City',
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      year: 2011,
      trackNumber: 2,
      discNumber: undefined,
      genre: 'Synthpop',
      destinationPath: "/dest/M83/Hurry Up, We're Dreaming/02 Midnight City.flac",
      fileName: '02 Midnight City.flac'
    });

    expect(
      buildTrackEditInitial(song, {
        current: {
          discNumber: 2,
          genre: 'Dream Pop'
        }
      })
    ).toEqual({
      title: 'Midnight City',
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      year: 2011,
      trackNumber: 2,
      discNumber: 2,
      genre: 'Dream Pop',
      destinationPath: "/dest/M83/Hurry Up, We're Dreaming/02 Midnight City.flac",
      fileName: '02 Midnight City.flac'
    });
  });

  it('snapshot seeds the song id, values and baseline', () => {
    const song = makeSong();
    const snapshot = seedTrackSnapshot(42, song, { discNumber: 1 });

    expect(snapshot.songId).toBe(42);
    expect(snapshot.values).toEqual({
      ...EMPTY_TAGS,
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
      discNumber: true,
      totalDiscs: false
    });
    expect(snapshot.snapshotTitle).toBe('Midnight City');
    expect(snapshot.snapshotArtist).toBe('M83');
    expect(hasUnsavedTagChanges(snapshot.values, snapshot.baseline)).toBe(false);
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
      discNumber: false,
      totalDiscs: false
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

  it('leaves out text fields nobody changed, so ones not loaded yet are not cleared', () => {
    const base = { ...EMPTY_TAGS, title: 'Midnight City' };
    const payload = buildUpdateMetadataPayload(
      { ...base, title: 'Midnight City (Live)' },
      { year: false, trackNumber: false, discNumber: false, totalDiscs: false },
      base
    );
    expect(payload).toEqual({ title: 'Midnight City (Live)' });
  });

  it('sends explicit clear flags only when previously populated numeric fields are cleared', () => {
    const payload = buildUpdateMetadataPayload(
      {
        ...EMPTY_TAGS,
        title: 'Midnight City',
        artist: 'M83',
        albumArtist: 'M83',
        album: "Hurry Up, We're Dreaming",
        year: '',
        trackNumber: '2',
        discNumber: '   ',
        totalDiscs: '',
        genre: 'Synthpop'
      },
      { year: true, trackNumber: true, discNumber: true, totalDiscs: true },
      EMPTY_TAGS
    );

    expect(payload).toEqual({
      title: 'Midnight City',
      artist: 'M83',
      albumArtist: 'M83',
      album: "Hurry Up, We're Dreaming",
      genre: 'Synthpop',
      clearYear: true,
      trackNumber: 2,
      clearDiscNumber: true,
      clearTotalDiscs: true
    });
  });

  it('omits clear flags when numeric fields were already empty', () => {
    const payload = buildUpdateMetadataPayload(
      {
        ...EMPTY_TAGS,
        title: 'Midnight City',
        artist: 'M83'
      },
      { year: false, trackNumber: false, discNumber: false, totalDiscs: false },
      EMPTY_TAGS
    );

    expect(payload.year).toBeUndefined();
    expect(payload.clearYear).toBeUndefined();
    expect(payload.trackNumber).toBeUndefined();
    expect(payload.clearTrackNumber).toBeUndefined();
    expect(payload.discNumber).toBeUndefined();
    expect(payload.clearDiscNumber).toBeUndefined();
    expect(payload.totalDiscs).toBeUndefined();
    expect(payload.clearTotalDiscs).toBeUndefined();
  });

  it('hydrates extended tags from EnrichmentDetail and sends only modified extended fields', () => {
    const snapshot = seedTrackSnapshot(42, makeSong(), {});
    const merged = mergeHydratedDetail(
      snapshot.values,
      snapshot.baseline,
      new Set<TagField>(),
      snapshot.hadNumericValue,
      {
        current: { title: 'Midnight City', artist: 'M83', discNumber: 1 },
        destinationPath: '/dest/02.flac',
        composer: 'Anthony Gonzalez',
        label: 'Naive',
        catalogNumber: 'NV823411',
        releaseDate: '2011-10-18',
        artistSort: 'M83',
        albumArtistSort: 'M83',
        isCompilation: false,
        totalDiscs: 2
      },
      snapshot.snapshotTitle,
      snapshot.snapshotArtist
    );

    expect(merged.values.composer).toBe('Anthony Gonzalez');
    expect(merged.values.label).toBe('Naive');
    expect(merged.values.catalogNumber).toBe('NV823411');
    expect(merged.values.releaseDate).toBe('2011-10-18');
    expect(merged.values.artistSort).toBe('M83');
    expect(merged.values.albumArtistSort).toBe('M83');
    expect(merged.values.isCompilation).toBe(false);
    expect(merged.values.totalDiscs).toBe('2');
    expect(merged.hadNumericValue.totalDiscs).toBe(true);
    expect(hasUnsavedTagChanges(merged.values, merged.baseline)).toBe(false);

    const edited = {
      ...merged.values,
      label: 'Mute',
      isCompilation: true,
      totalDiscs: '3'
    };
    expect(hasUnsavedTagChanges(edited, merged.baseline)).toBe(true);

    const payload = buildUpdateMetadataPayload(edited, merged.hadNumericValue, merged.baseline);
    expect(payload).toEqual({
      year: 2011,
      trackNumber: 2,
      discNumber: 1,
      totalDiscs: 3,
      label: 'Mute',
      isCompilation: true
    });
  });

  it('tracks dirty state across Tags and Lyrics tabs and builds manual lyrics payloads', () => {
    const tagSnapshot = seedTrackSnapshot(42, makeSong(), {});
    const lyricsBase = seedLyricsValues({
      id: 42,
      lyricsStatus: 'Fetched',
      isInstrumental: false,
      synced: '[00:01.00] Line 1',
      plain: 'Line 1'
    });
    expect(defaultLyricsMode(lyricsBase)).toBe('synced');
    expect(
      hasAnyUnsavedTrackChanges(tagSnapshot.values, tagSnapshot.baseline, lyricsBase, lyricsBase)
    ).toBe(false);

    // Dirty only in Lyrics tab
    const editedLyrics = { ...lyricsBase, syncedLyrics: '[00:01.00] Line 1\n[00:05.00] Line 2' };
    expect(hasUnsavedLyricsChanges(editedLyrics, lyricsBase)).toBe(true);
    expect(
      hasAnyUnsavedTrackChanges(tagSnapshot.values, tagSnapshot.baseline, editedLyrics, lyricsBase)
    ).toBe(true);

    // Preserves dirty lyrics keystrokes when hydration arrives late
    const hydrated = mergeHydratedLyrics(
      editedLyrics,
      createEmptyLyricsValues(),
      new Set<LyricsField>(['syncedLyrics']),
      { id: 42, synced: '[00:01.00] Server', plain: 'Server plain', isInstrumental: false }
    );
    expect(hydrated.values.syncedLyrics).toBe('[00:01.00] Line 1\n[00:05.00] Line 2');
    expect(hydrated.values.plainLyrics).toBe('Server plain');

    expect(buildUpdateLyricsPayload(editedLyrics)).toEqual({
      isInstrumental: false,
      syncedLyrics: '[00:01.00] Line 1\n[00:05.00] Line 2',
      plainLyrics: 'Line 1'
    });

    expect(buildUpdateLyricsPayload({ ...editedLyrics, isInstrumental: true })).toEqual({
      isInstrumental: true,
      syncedLyrics: null,
      plainLyrics: null
    });
  });

  it('rejects non-positive or non-numeric values for Year, Track #, and Disc #', () => {
    const base = seedTrackSnapshot(42, makeSong(), { discNumber: 1 });
    expect(() =>
      buildUpdateMetadataPayload({ ...base.values, year: '0' }, base.hadNumericValue, base.baseline)
    ).toThrow('Year must be a positive whole number.');
    expect(() =>
      buildUpdateMetadataPayload(
        { ...base.values, discNumber: 'abc' },
        base.hadNumericValue,
        base.baseline
      )
    ).toThrow('Disc # must be a positive whole number.');
    expect(() =>
      buildUpdateMetadataPayload(
        { ...base.values, trackNumber: '-2' },
        base.hadNumericValue,
        base.baseline
      )
    ).toThrow(
      expect.objectContaining({
        field: 'trackNumber',
        message: 'Track # must be a positive whole number.'
      })
    );
  });
});
