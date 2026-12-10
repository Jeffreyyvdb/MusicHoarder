import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { LibraryPlaylist } from '#lib/api-client.ts';

const testPlaylist: LibraryPlaylist = {
  id: 42,
  name: 'Road Trip',
  songIds: [1, 2, 3],
  addedSongIds: [],
  missingCount: 0,
  source: null,
  createdAtUtc: '2026-12-01T00:00:00Z',
  updatedAtUtc: '2026-12-01T00:00:00Z'
} as unknown as LibraryPlaylist;

const mockSongsState = {
  songs: [] as unknown[],
  songsById: new Map(),
  isLoading: false,
  hasLoaded: false,
  loaded: false,
  error: null as string | null,
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  startLive: vi.fn(),
  stopLive: vi.fn()
};

const mockPlaylistsState = {
  byId: new Map<number, LibraryPlaylist>([[42, testPlaylist]]),
  revalidate: vi.fn()
};

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/playlists/42'),
    data: {
      user: { id: 'u1', email: 'owner@example.com', role: 'Admin', isAdmin: true, capabilities: [] }
    }
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));
vi.mock('#lib/stores/playlists.svelte.ts', () => ({
  playlistsStore: mockPlaylistsState,
  playlistSongs: () => []
}));

const { default: PlaylistDetailV2 } = await import('./PlaylistDetailV2.svelte');

describe('PlaylistDetailV2 error state', () => {
  it('renders LoadErrorState with Retry instead of EmptyState when songsStore.error is set and zero songs are loaded', () => {
    mockSongsState.error = 'Service unavailable';
    mockSongsState.isLoading = false;
    mockSongsState.songs = [];

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load tracks");
    expect(body).toContain('Service unavailable');
    expect(body).toContain('Retry');
    expect(body).not.toContain('This playlist is empty');
    expect(body).not.toContain('Nothing here yet');
  });

  it('keeps LoadErrorState visible with Retry disabled while retrying', () => {
    mockSongsState.error = 'Service unavailable';
    mockSongsState.isLoading = true;
    mockSongsState.songs = [];

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('role="alert"');
    expect(body).toContain('Retry');
    expect(body).toContain('disabled');
  });

  it('renders EmptyState when there is no error and the playlist has zero songs', () => {
    mockSongsState.error = null;
    mockSongsState.isLoading = false;
    mockSongsState.songs = [];

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('This playlist is empty');
    expect(body).not.toContain('role="alert"');
  });
});
