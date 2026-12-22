import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { updateSongMetadata, uploadSongCover, type ApiSong } from '#lib/api-client.ts';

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
