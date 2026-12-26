import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong } from '#lib/api/songs.ts';
import { parseBrowseFilter } from '#lib/browse-filter.ts';

const mockSongsState = {
  songs: [] as ApiSong[],
  builtSongs: [] as ApiSong[],
  trackListSongs: [] as ApiSong[],
  songsById: new Map<number, ApiSong>(),
  albums: [] as unknown[],
  leadArtistGroups: [] as unknown[],
  genreGroups: [] as unknown[],
  decadeGroups: [] as unknown[],
  isLoading: false,
  hasLoaded: true,
  loaded: true,
  error: null as string | null,
  grantors: [] as unknown[],
  likedAtOf: (song: ApiSong) => song.likedAtUtc ?? null,
  ratingOf: (song: ApiSong) => song.rating ?? null,
  playStatsOf: () => ({ playCount: 0 }),
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  startLive: vi.fn(),
  stopLive: vi.fn()
};

const mockAlbumFilterResource = {
  isReady: true,
  isError: false,
  isRetrying: false,
  data: null as { key: string; dtos: unknown[] } | null,
  load: vi.fn(),
  retry: vi.fn(),
  reset: vi.fn(),
  cancel: vi.fn()
};

const mockPage = await vi.hoisted(async () => {
  const { testPage } = await import('#lib/testing/test-page.ts');
  return testPage('/library?year=1994');
});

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
vi.mock('#lib/async-resource.svelte.ts', () => ({
  createAsyncResource: () => mockAlbumFilterResource
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));
vi.mock('#lib/components/file-browser/Cover.svelte', () => ({ default: () => {} }));

const { default: ActiveBrowseFiltersV2 } = await import('./ActiveBrowseFiltersV2.svelte');
const { default: LibraryAlbumsViewV2 } = await import('./LibraryAlbumsViewV2.svelte');
const { default: LibraryTracksViewV2 } = await import('./LibraryTracksViewV2.svelte');

function makeSong(overrides: Partial<ApiSong>): ApiSong {
  return {
    id: 1,
    fileName: 'track.flac',
    extension: '.flac',
    title: 'Dummy Track',
    artist: 'Portishead',
    albumArtist: 'Portishead',
    album: 'Dummy',
    year: 1994,
    genre: 'Electronic',
    durationSeconds: 210,
    fileSizeBytes: 12_000_000,
    isBuilt: true,
    enrichmentStatus: 'Complete',
    releaseClassification: 'Released',
    ...overrides
  } as ApiSong;
}

describe('ActiveBrowseFiltersV2', () => {
  it('renders separate removable pills with accessible labels for each active browse facet', () => {
    const browse = parseBrowseFilter(
      new URLSearchParams('genre=Electronic&decade=1990s&year=1994&format=lossless&artist=Bjork')
    )!;
    const { body } = render(ActiveBrowseFiltersV2, { props: { browse } });

    expect(body).toContain('aria-label="Active browse filters"');
    expect(body).toContain('aria-label="Remove artist filter Bjork"');
    expect(body).toContain('aria-label="Remove genre filter Electronic"');
    expect(body).toContain('aria-label="Remove decade filter 1990s"');
    expect(body).toContain('aria-label="Remove year filter 1994"');
    expect(body).toContain('aria-label="Remove format filter Lossless"');
    expect(body).toContain('Clear');
  });

  it('renders Unknown as the removable chip label for year=unknown and decade=unknown', () => {
    const unknownYear = parseBrowseFilter(new URLSearchParams('year=unknown'))!;
    const yearRender = render(ActiveBrowseFiltersV2, { props: { browse: unknownYear } });
    expect(yearRender.body).toContain('aria-label="Remove year filter Unknown"');
    expect(yearRender.body).toContain('Unknown');

    const unknownDecade = parseBrowseFilter(new URLSearchParams('decade=unknown'))!;
    const decadeRender = render(ActiveBrowseFiltersV2, { props: { browse: unknownDecade } });
    expect(decadeRender.body).toContain('aria-label="Remove decade filter Unknown"');
    expect(decadeRender.body).toContain('Unknown');
  });
});

describe('LibraryAlbumsViewV2 and LibraryTracksViewV2 browse filter chips and search empty states', () => {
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

    const song = makeSong({ id: 1, likedAtUtc: '2026-01-01T00:00:00Z' });
    mockSongsState.songs = [song];
    mockSongsState.builtSongs = [song];
    mockSongsState.trackListSongs = [song];
    mockSongsState.songsById = new Map([[song.id, song]]);
    mockSongsState.albums = [];
    mockSongsState.isLoading = false;
    mockSongsState.hasLoaded = true;
    mockSongsState.loaded = true;
    mockSongsState.error = null;
  });

  it('renders a removable year chip on /library?year=1994 and /library?year=unknown', () => {
    mockPage.url = new URL('http://localhost/library?year=1994');
    const yearView = render(LibraryAlbumsViewV2);
    expect(yearView.body).toContain('aria-label="Remove year filter 1994"');
    expect(yearView.body).toContain('1994');
    expect(yearView.body).toContain('Clear');

    mockPage.url = new URL('http://localhost/library?year=unknown');
    const unknownView = render(LibraryAlbumsViewV2);
    expect(unknownView.body).toContain('aria-label="Remove year filter Unknown"');
    expect(unknownView.body).toContain('Unknown');
    expect(unknownView.body).toContain('Clear');
  });

  it('renders dual-action search empty state on /library?genre=Electronic when search has no matches', () => {
    mockPage.url = new URL('http://localhost/library?genre=Electronic');
    mockAlbumFilterResource.data = {
      key: ['', '', 'Electronic', '', '', false].join('\u0000'),
      dtos: []
    };
    storage.set('mh-lib-search:albums', 'Discovery');

    const { body } = render(LibraryAlbumsViewV2);

    expect(body).toContain('No results for “Discovery”');
    expect(body).toContain('Nothing matches both the search and the filters.');
    expect(body).toContain('Clear filters');
    expect(body).toContain('Clear search');
  });

  it('renders separate removable chips on /tracks?genre=Electronic&decade=1990s&format=lossless', () => {
    mockPage.url = new URL('http://localhost/tracks?genre=Electronic&decade=1990s&format=lossless');

    const { body } = render(LibraryTracksViewV2);

    expect(body).toContain('aria-label="Remove genre filter Electronic"');
    expect(body).toContain('aria-label="Remove decade filter 1990s"');
    expect(body).toContain('aria-label="Remove format filter Lossless"');
    expect(body).not.toContain('Electronic · 1990s · Lossless');
  });

  it('renders dual-action search empty state on /tracks?year=1994 and /tracks?f=mh-liked&year=1994', () => {
    storage.set('mh-lib-search:tracks', 'Nonexistent');

    mockPage.url = new URL('http://localhost/tracks?year=1994');
    const yearSearch = render(LibraryTracksViewV2);
    expect(yearSearch.body).toContain('No results for “Nonexistent”');
    expect(yearSearch.body).toContain('Nothing matches both the search and the filters.');
    expect(yearSearch.body).toContain('Clear filters');
    expect(yearSearch.body).toContain('Clear search');

    mockPage.url = new URL('http://localhost/tracks?f=mh-liked&year=1994');
    const favYearSearch = render(LibraryTracksViewV2);
    expect(favYearSearch.body).toContain('No results for “Nonexistent”');
    expect(favYearSearch.body).toContain('Nothing matches both the search and the filters.');
    expect(favYearSearch.body).toContain('Clear filters');
    expect(favYearSearch.body).toContain('Clear search');
  });
});
