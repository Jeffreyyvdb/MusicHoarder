import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong } from '#lib/api-client.ts';

const mockSongsState = {
  songs: [] as ApiSong[],
  builtSongs: [] as ApiSong[],
  songsById: new Map<number, ApiSong>(),
  albums: [] as unknown[],
  leadArtistGroups: [] as unknown[],
  isLoading: false,
  hasLoaded: true,
  loaded: true,
  error: null as string | null,
  grantors: [] as unknown[],
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  startLive: vi.fn(),
  stopLive: vi.fn()
};

const mockArtistShelves = {
  settled: true,
  following: [] as unknown[],
  suggestions: [] as unknown[],
  load: vi.fn(),
  revalidate: vi.fn()
};

const mockPage = {
  url: new URL('http://localhost/artists'),
  data: {
    user: {
      id: 'u1',
      email: 'owner@example.com',
      role: 'Admin',
      isAdmin: true,
      capabilities: ['DownloadMusic']
    }
  }
};

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  afterNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn()
}));
vi.mock('$app/state', () => ({
  page: mockPage
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));
vi.mock('#lib/stores/artist-shelves.svelte.ts', () => ({
  artistShelves: mockArtistShelves
}));

const { default: LibraryArtistsViewV2 } = await import('./LibraryArtistsViewV2.svelte');

function makeSong(overrides: Partial<ApiSong>): ApiSong {
  return {
    id: 1,
    title: 'Track',
    artist: 'Radiohead',
    albumArtist: 'Radiohead',
    album: 'OK Computer',
    isBuilt: true,
    enrichmentStatus: 'Complete',
    releaseClassification: 'Released',
    ...overrides
  } as ApiSong;
}

describe('LibraryArtistsViewV2 filter-aware empty states', () => {
  let storage: Map<string, string>;

  beforeEach(() => {
    storage = new Map<string, string>();
    vi.stubGlobal('window', {
      matchMedia: () => ({
        matches: false,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn()
      }),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn()
    });
    vi.stubGlobal('sessionStorage', {
      getItem: (key: string) => storage.get(key) ?? null,
      setItem: (key: string, value: string) => {
        storage.set(key, value);
      }
    });

    mockSongsState.songs = [];
    mockSongsState.builtSongs = [];
    mockSongsState.leadArtistGroups = [];
    mockSongsState.isLoading = false;
    mockSongsState.hasLoaded = true;
    mockSongsState.loaded = true;
    mockSongsState.error = null;
    mockArtistShelves.settled = true;
  });

  it('shows No unreleased artists and Show all artists when unreleased filter hides all artists', () => {
    // A multi-artist unreleased track whose combined albumArtist does not match any discrete
    // artist under primaryOnly mode leaves buildArtistGroups empty while unreleased.active is true.
    const unreleasedSong = makeSong({
      id: 10,
      title: 'Collab Leak',
      albumArtist: 'Artist A & Artist B',
      artist: 'Artist A; Artist B',
      artists: 'Artist A; Artist B',
      releaseClassification: 'Unreleased'
    });
    mockSongsState.songs = [unreleasedSong];
    mockSongsState.builtSongs = [unreleasedSong];
    storage.set('mh-lib-unreleased-only', '1');

    const { body } = render(LibraryArtistsViewV2);

    expect(body).toContain('No unreleased artists');
    expect(body).toContain('Show all artists');
    expect(body).not.toContain('No artists yet');
  });

  it('shows Clear filters and Clear search when searching with unreleased filter active', () => {
    const unreleasedSong = makeSong({
      id: 11,
      title: 'Unreleased Demo',
      albumArtist: 'Kanye West',
      artist: 'Kanye West',
      releaseClassification: 'Unreleased'
    });
    mockSongsState.songs = [unreleasedSong];
    mockSongsState.builtSongs = [unreleasedSong];
    storage.set('mh-lib-unreleased-only', '1');
    storage.set('mh-lib-search:artists', 'Radiohead');

    const { body } = render(LibraryArtistsViewV2);

    expect(body).toContain('No results for “Radiohead”');
    expect(body).toContain('Nothing matches both the search and the filters.');
    expect(body).toContain('Clear filters');
    expect(body).toContain('Clear search');
  });

  it('shows only Clear search when searching without unreleased filter active', () => {
    const song = makeSong({ id: 12, albumArtist: 'Radiohead', artist: 'Radiohead' });
    mockSongsState.songs = [song];
    mockSongsState.builtSongs = [song];
    storage.set('mh-lib-search:artists', 'Nonexistent');

    const { body } = render(LibraryArtistsViewV2);

    expect(body).toContain('No results for “Nonexistent”');
    expect(body).toContain('Check the spelling or try another search.');
    expect(body).toContain('Clear search');
    expect(body).not.toContain('Clear filters');
  });
});
