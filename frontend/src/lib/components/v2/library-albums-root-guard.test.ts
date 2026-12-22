import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { AlbumSummary } from '#lib/api-client.ts';
import type { SearchStatusAnnouncerOptions } from '#lib/hooks/search-status-announcer.svelte.ts';

const sampleAlbum: AlbumSummary = {
  key: 'daft-punk/discovery',
  folderKeys: ['daft-punk/discovery'],
  nameKey: 'daft punk::discovery',
  title: 'Discovery',
  artist: 'Daft Punk',
  year: 2001,
  trackCount: 14,
  durationSeconds: 3650,
  byteSize: 450_000_000,
  genre: 'Electronic',
  label: 'Virgin',
  catalogNumber: null,
  upc: null,
  releaseDate: '2001-03-12',
  musicBrainzReleaseId: null,
  coverSongId: null,
  addedAtUtc: '2026-01-01T00:00:00Z',
  playCount: 5,
  trackIds: [1],
  coverUrl: null,
  songs: []
};

const mockSongsState = {
  songs: [{ id: 1, title: 'One More Time', artist: 'Daft Punk', album: 'Discovery' }] as unknown[],
  builtSongs: [{ id: 1 }] as unknown[],
  songsById: new Map(),
  albums: [sampleAlbum] as AlbumSummary[],
  leadArtistGroups: [{ name: 'Daft Punk' }] as unknown[],
  detailAlbums: [] as unknown[],
  detailAlbumsState: 'idle' as const,
  isLoading: false,
  hasLoaded: true,
  loaded: true,
  error: null as string | null,
  grantors: [] as unknown[],
  grantorOf: () => null,
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  refreshAlbums: vi.fn(),
  ensureLoaded: vi.fn(),
  startLive: vi.fn(),
  stopLive: vi.fn(),
  toggleLike: vi.fn(),
  ensureDetailAlbums: vi.fn(),
  findAlbumByKey: () => null
};

const mockPage = {
  url: new URL('http://localhost/library'),
  data: {
    user: {
      id: 'u1',
      email: 'owner@example.com',
      role: 'Admin',
      isAdmin: true,
      capabilities: []
    }
  }
};

const capturedAnnouncer: { options: SearchStatusAnnouncerOptions | null } = { options: null };
const indexForSearchSpy = vi.fn();
const filterBySearchSpy = vi.fn();
const sortAlbumsSpy = vi.fn();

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
vi.mock('#lib/hooks/search-status-announcer.svelte.ts', () => ({
  useSearchStatusAnnouncer: (options: SearchStatusAnnouncerOptions) => {
    capturedAnnouncer.options = options;
  }
}));
vi.mock('#lib/components/v2/YourLibraryV2.svelte', () => ({
  default: (renderer: { push: (chunk: string) => void }) => {
    renderer.push('<div data-mock="your-library"></div>');
  }
}));
vi.mock('#lib/search/match.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/search/match.ts')>();
  return {
    ...actual,
    indexForSearch: (...args: Parameters<typeof actual.indexForSearch>) => {
      indexForSearchSpy(...args);
      return actual.indexForSearch(...args);
    },
    filterBySearch: (...args: Parameters<typeof actual.filterBySearch>) => {
      filterBySearchSpy(...args);
      return actual.filterBySearch(...args);
    }
  };
});
vi.mock('#lib/api-client.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/api-client.ts')>();
  return {
    ...actual,
    fetchAlbumCanonicalStatuses: vi.fn(async () => new Map()),
    sortAlbums: (...args: Parameters<typeof actual.sortAlbums>) => {
      sortAlbumsSpy(...args);
      return actual.sortAlbums(...args);
    }
  };
});

const { default: LibraryAlbumsViewV2 } = await import('./LibraryAlbumsViewV2.svelte');

describe('LibraryAlbumsViewV2 unified library root guards', () => {
  beforeEach(() => {
    capturedAnnouncer.options = null;
    indexForSearchSpy.mockClear();
    filterBySearchSpy.mockClear();
    sortAlbumsSpy.mockClear();
    mockPage.url = new URL('http://localhost/library');
  });

  it('disables the albums search announcer and skips album indexing/sorting on unified /library root', () => {
    const { body } = render(LibraryAlbumsViewV2);

    expect(body).toContain('data-mock="your-library"');
    expect(capturedAnnouncer.options).not.toBeNull();
    expect(capturedAnnouncer.options?.enabled?.()).toBe(false);
    expect(indexForSearchSpy).not.toHaveBeenCalled();
    expect(filterBySearchSpy).not.toHaveBeenCalled();
    expect(sortAlbumsSpy).not.toHaveBeenCalled();
  });

  it('enables the albums search announcer and evaluates album grid derivations on /library?view=source', () => {
    mockPage.url = new URL('http://localhost/library?view=source');
    const { body } = render(LibraryAlbumsViewV2);

    expect(body).not.toContain('data-mock="your-library"');
    expect(body).toContain('Discovery');
    expect(capturedAnnouncer.options?.enabled?.()).toBe(true);
    expect(indexForSearchSpy).toHaveBeenCalled();
    expect(filterBySearchSpy).toHaveBeenCalled();
    expect(sortAlbumsSpy).toHaveBeenCalled();
  });

  it('enables the albums search announcer on /library?year= browse filters', () => {
    mockPage.url = new URL('http://localhost/library?year=2001');
    const { body } = render(LibraryAlbumsViewV2);

    expect(body).not.toContain('data-mock="your-library"');
    expect(capturedAnnouncer.options?.enabled?.()).toBe(true);
  });

  it('disables the albums search announcer on /library?artist= drill-ins', () => {
    mockPage.url = new URL('http://localhost/library?artist=Daft+Punk');
    const artistRender = render(LibraryAlbumsViewV2);
    expect(artistRender.body).not.toContain('data-mock="your-library"');
    expect(capturedAnnouncer.options?.enabled?.()).toBe(false);
  });

  it('disables the albums search announcer on /library?album= drill-ins', () => {
    mockPage.url = new URL('http://localhost/library?album=daft-punk%2Fdiscovery');
    const albumRender = render(LibraryAlbumsViewV2);
    expect(albumRender.body).not.toContain('data-mock="your-library"');
    expect(capturedAnnouncer.options?.enabled?.()).toBe(false);
  });

  it('guards statusAlbums with isUnifiedLibraryRoot || albumKey while preserving song lifecycle hooks', () => {
    const source = readFileSync(join(import.meta.dirname, 'LibraryAlbumsViewV2.svelte'), 'utf8');

    expect(source).toMatch(
      /const statusAlbums = \$derived\(\s*isUnifiedLibraryRoot \|\| albumKey \? \[\] : isAlbumFilterActive \? scopedAlbums : allAlbums\s*\);/
    );
    expect(source).toContain('enabled: () => !isUnifiedLibraryRoot && !albumKey && !isArtistView');
    expect(source).toContain('useSongsStoreLifecycle();');
    expect(source).toContain('useSongDeepLink({ preserveAlbumContext: () => true });');
  });
});
