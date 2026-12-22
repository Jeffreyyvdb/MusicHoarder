import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong, GroupSummary } from '#lib/api-client.ts';

let mockIsMobile = false;

const mockArtistGroup: GroupSummary = {
  key: 'radiohead',
  label: 'Radiohead',
  albumCount: 1,
  trackCount: 12,
  byteSize: 120_000_000,
  durationSeconds: 3200,
  coverArtist: 'Radiohead',
  coverTitle: 'OK Computer',
  coverUrl: null
};

const mockSongsState = {
  songs: [] as ApiSong[],
  builtSongs: [] as ApiSong[],
  songsById: new Map<number, ApiSong>(),
  albums: [] as unknown[],
  leadArtistGroups: [] as GroupSummary[],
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
  settled: false,
  follows: null as unknown[] | null,
  suggestions: null as unknown[] | null,
  pending: new Set<string>(),
  load: vi.fn(),
  follow: vi.fn()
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
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mockIsMobile;
    }
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));
vi.mock('#lib/stores/artist-shelves.svelte.ts', () => ({
  artistShelves: mockArtistShelves
}));
vi.mock('#lib/components/file-browser/Cover.svelte', () => ({ default: () => {} }));

const { default: LibraryArtistsViewV2 } = await import('./LibraryArtistsViewV2.svelte');

describe('LibraryArtistsViewV2 shelvesPending skeleton state', () => {
  let storage: Map<string, string>;

  beforeEach(() => {
    storage = new Map<string, string>();
    mockIsMobile = false;
    vi.stubGlobal('window', {
      matchMedia: () => ({
        matches: mockIsMobile,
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
    mockSongsState.leadArtistGroups = [mockArtistGroup];
    mockSongsState.isLoading = false;
    mockSongsState.hasLoaded = true;
    mockSongsState.loaded = true;
    mockSongsState.error = null;
    mockArtistShelves.settled = false;
    mockArtistShelves.follows = null;
    mockArtistShelves.suggestions = null;
  });

  it('renders a desktop circular portrait skeleton inside SkeletonRegion while shelves are pending', () => {
    mockIsMobile = false;
    mockArtistShelves.settled = false;

    const { body } = render(LibraryArtistsViewV2);

    expect(body).toContain('data-slot="skeleton-region"');
    expect(body).toContain('role="status"');
    expect(body).toContain('aria-busy="true"');
    expect(body).toContain('Loading artists…');
    expect(body).toContain('data-slot="skeleton"');
    expect(body).toContain('motion-reduce:animate-none');
    expect(body).toContain('aspect-square w-full rounded-full');
    expect(body).not.toContain('Filter by letter');
    expect(body).not.toContain('Radiohead');
  });

  it('renders compact mobile list skeleton rows inside SkeletonRegion while shelves are pending', () => {
    mockIsMobile = true;
    mockArtistShelves.settled = false;

    const { body } = render(LibraryArtistsViewV2);

    expect(body).toContain('data-slot="skeleton-region"');
    expect(body).toContain('Loading artists…');
    expect(body).toContain('size-11 shrink-0 rounded-full');
    expect(body).not.toContain('aspect-square w-full rounded-full');
    expect(body).not.toContain('Radiohead');
  });

  it('mounts LibraryArtistsGridV2 normally once artistShelves.settled becomes true', () => {
    mockIsMobile = false;
    mockArtistShelves.settled = true;

    const { body } = render(LibraryArtistsViewV2);

    expect(body).not.toContain('data-slot="skeleton-region"');
    expect(body).not.toContain('Loading artists…');
    expect(body).toContain('Filter by letter');
    expect(body).toContain('Radiohead');
  });
});
