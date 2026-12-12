import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { LibraryPlaylist } from '#lib/api-client.ts';

const mockSongsState = {
  songs: [] as unknown[],
  builtSongs: [] as unknown[],
  songsById: new Map(),
  albums: [] as unknown[],
  leadArtistGroups: [] as unknown[],
  trackListSongs: [] as unknown[],
  playsShown: new Map<number, number>(),
  likeOverrides: new Map<number, boolean>(),
  isLoading: false,
  hasLoaded: true,
  loaded: true,
  error: null as string | null,
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  startLive: vi.fn(),
  stopLive: vi.fn()
};

const mockPlaylistsState = {
  playlists: [] as LibraryPlaylist[],
  byId: new Map<number, LibraryPlaylist>(),
  canExport: false,
  isLoading: false,
  hasLoaded: true,
  error: null as string | null,
  load: vi.fn(),
  revalidate: vi.fn()
};

const mockLibraryFeedState = {
  feedFor: () => ({
    localTrackCount: 0,
    localNeedsReviewCount: 0,
    items: []
  }),
  baseFor: () => ({
    localTrackCount: 0,
    localNeedsReviewCount: 0,
    items: [],
    albumsByKey: new Map(),
    playlistsById: new Map()
  })
};

const mockPage = {
  url: new URL('http://localhost/overview'),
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
vi.mock('#lib/stores/playlists.svelte.ts', () => ({
  playlistsStore: mockPlaylistsState,
  playlistSongs: () => []
}));
vi.mock('#lib/stores/library-feed.svelte.ts', () => ({
  libraryFeedStore: mockLibraryFeedState
}));

const { default: LibraryOverviewV2 } = await import('./LibraryOverviewV2.svelte');

const SAMPLE_PLAYLIST: LibraryPlaylist = {
  id: 1,
  name: 'Road Trip',
  source: null,
  songIds: [],
  addedSongIds: [],
  missingCount: 0,
  exportToLibrary: false,
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z'
};

describe('LibraryOverviewV2 URL filters and per-filter states', () => {
  beforeEach(() => {
    mockPage.url = new URL('http://localhost/overview');
    mockPage.data.user = {
      id: 'u1',
      email: 'owner@example.com',
      role: 'Admin',
      isAdmin: true,
      capabilities: ['DownloadMusic']
    };
    mockSongsState.builtSongs = [];
    mockSongsState.albums = [];
    mockSongsState.leadArtistGroups = [];
    mockSongsState.error = null;
    mockSongsState.isLoading = false;
    mockPlaylistsState.playlists = [];
    mockPlaylistsState.hasLoaded = true;
    mockPlaylistsState.isLoading = false;
    mockPlaylistsState.error = null;
    mockLibraryFeedState.feedFor = () => ({
      localTrackCount: 0,
      localNeedsReviewCount: 0,
      items: []
    });
  });

  it('renders Discover empty state when ?filter=discover has zero built songs and playlists exist', () => {
    mockPage.url = new URL('http://localhost/overview?filter=discover');
    mockPlaylistsState.playlists = [SAMPLE_PLAYLIST];

    const { body } = render(LibraryOverviewV2);

    expect(body).toContain('Nothing to discover yet');
    expect(body).toContain('Scan library');
    expect(body).toContain('Browse Discover');
    expect(body).toContain('Show all');
    expect(body).toContain('Local');
  });

  it('renders Recents empty state when ?filter=recents has zero built songs and playlists exist', () => {
    mockPage.url = new URL('http://localhost/overview?filter=recents');
    mockPlaylistsState.playlists = [SAMPLE_PLAYLIST];

    const { body } = render(LibraryOverviewV2);

    expect(body).toContain('Nothing in Recents yet');
    expect(body).toContain('Show all');
  });

  it('renders a polite loading status on ?filter=recents while playlistsStore is hydrating', () => {
    mockPage.url = new URL('http://localhost/overview?filter=recents');
    mockPlaylistsState.hasLoaded = false;
    mockPlaylistsState.isLoading = true;

    const { body } = render(LibraryOverviewV2);

    expect(body).toContain('role="status"');
    expect(body).toContain('Loading recents…');
  });

  it('renders a polite loading status on ?filter=playlists before playlistsStore hydrates', () => {
    mockPage.url = new URL('http://localhost/overview?filter=playlists');
    mockPlaylistsState.hasLoaded = false;
    mockPlaylistsState.isLoading = true;

    const { body } = render(LibraryOverviewV2);

    expect(body).toContain('role="status"');
    expect(body).toContain('Loading playlists…');
    expect(body).not.toContain('No playlists yet');
  });

  it('renders LoadErrorState on ?filter=playlists when playlistsStore fails with zero playlists', () => {
    mockPage.url = new URL('http://localhost/overview?filter=playlists');
    mockPlaylistsState.hasLoaded = false;
    mockPlaylistsState.isLoading = false;
    mockPlaylistsState.error = 'Service unavailable';

    const { body } = render(LibraryOverviewV2);

    expect(body).toContain("Couldn't load playlists");
    expect(body).toContain('Service unavailable');
    expect(body).toContain('Retry');
  });

  it('clamps ?filter=local to All for non-admin users without rendering the Local pill', () => {
    mockPage.url = new URL('http://localhost/overview?filter=local');
    mockPage.data.user = {
      id: 'u2',
      email: 'friend@example.com',
      role: 'Member',
      isAdmin: false,
      capabilities: []
    };
    mockPlaylistsState.playlists = [SAMPLE_PLAYLIST];

    const { body } = render(LibraryOverviewV2);

    expect(body).toContain('Your playlists');
    expect(body).toContain('Road Trip');
    expect(body).not.toContain('>Local<');
  });
});
