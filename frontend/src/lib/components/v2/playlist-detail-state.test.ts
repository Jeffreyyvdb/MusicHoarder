import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong, LibraryPlaylist } from '#lib/api-client.ts';
import type { RowAction } from '#lib/components/ui/row-action-menu/index.ts';
import { playlistSortPrefs } from '#lib/stores/playlist-sort-prefs.svelte.ts';
import {
  applyPendingOrder,
  computePlaylistReorder,
  createPlaylistReorderQueue,
  formatPlaylistMoveAnnouncement,
  playlistReorderBounds,
  playlistRowMoveCapabilities,
  type PendingPlaylistOrder
} from './playlist-reorder.ts';

function makeSong(id: number, title: string): ApiSong {
  return {
    id,
    title,
    artist: 'Artist',
    album: 'Album',
    albumArtist: 'Artist',
    durationSeconds: 210,
    originKind: 'Downloaded',
    isBuilt: true
  } as unknown as ApiSong;
}

const testPlaylist: LibraryPlaylist = {
  id: 42,
  name: 'Road Trip',
  songIds: [1, 2, 3],
  addedSongIds: [1, 2, 3],
  missingCount: 0,
  source: null,
  createdAtUtc: '2026-12-01T00:00:00Z',
  updatedAtUtc: '2026-12-01T00:00:00Z'
} as unknown as LibraryPlaylist;

const mockSongsState = {
  songs: [] as ApiSong[],
  songsById: new Map<number, ApiSong>(),
  isLoading: false,
  hasLoaded: false,
  loaded: false,
  error: null as string | null,
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  startLive: vi.fn(),
  stopLive: vi.fn(),
  likedAtOf: vi.fn(() => null),
  toggleLike: vi.fn()
};

const mockPlaylistsState = {
  byId: new Map<number, LibraryPlaylist>([[42, testPlaylist]]),
  isLoading: false,
  hasLoaded: true,
  error: null as string | null,
  load: vi.fn(),
  revalidate: vi.fn(),
  reorder: vi.fn()
};

type CapturedMenuProps = {
  groups: RowAction[][];
  triggerProps?: Record<string, unknown>;
  onCloseAutoFocus?: (e: Event) => void;
};

const capturedMenus: CapturedMenuProps[] = [];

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
  playlistSongs: (
    playlist: Pick<LibraryPlaylist, 'songIds'>,
    songsById: ReadonlyMap<number, ApiSong>
  ) => {
    const out: ApiSong[] = [];
    for (const songId of playlist.songIds) {
      const song = songsById.get(songId);
      if (song) out.push(song);
    }
    return out;
  }
}));
vi.mock('#lib/components/ui/row-action-menu/index.ts', async () => {
  const actual = await vi.importActual<
    typeof import('#lib/components/ui/row-action-menu/index.ts')
  >('#lib/components/ui/row-action-menu/index.ts');
  const realShell = actual.RowActionMenuShell as unknown as (
    renderer: unknown,
    props: CapturedMenuProps
  ) => void;
  return {
    ...actual,
    RowActionMenuShell: (renderer: unknown, props: CapturedMenuProps) => {
      capturedMenus.push({
        groups: props.groups,
        triggerProps: props.triggerProps,
        onCloseAutoFocus: props.onCloseAutoFocus
      });
      return realShell(renderer, props);
    }
  };
});

const { default: PlaylistDetailV2 } = await import('./PlaylistDetailV2.svelte');
const { default: TrackRowMenu } = await import('./TrackRowMenu.svelte');

beforeEach(() => {
  capturedMenus.length = 0;
  playlistSortPrefs.init('u1');
  playlistSortPrefs.set(42, { key: 'custom', dir: 'asc' });
  playlistSortPrefs.set(98, { key: 'custom', dir: 'asc' });
  playlistSortPrefs.set(99, { key: 'custom', dir: 'asc' });
  mockSongsState.songs = [];
  mockSongsState.songsById = new Map();
  mockSongsState.error = null;
  mockSongsState.isLoading = false;
  mockPlaylistsState.byId = new Map<number, LibraryPlaylist>([[42, testPlaylist]]);
  mockPlaylistsState.isLoading = false;
  mockPlaylistsState.hasLoaded = true;
  mockPlaylistsState.error = null;
  mockPlaylistsState.load.mockReset();
  mockPlaylistsState.reorder.mockReset();
});

describe('offline playlist playback', () => {
  it('keeps unavailable tracks visible but disables their buttons and removes playback actions', async () => {
    const { offlineStore } = await import('#lib/stores/offline.svelte.ts');
    const { parseDownloads } = await import('#lib/native/downloads.ts');
    const songs = [makeSong(1, 'Nightcall'), makeSong(2, 'Midnight City')];
    mockSongsState.songs = songs;
    mockSongsState.songsById = new Map(songs.map((s) => [s.id, s]));
    offlineStore.updateReady(parseDownloads({ songs: [{ id: 2, state: 'ready' }] }));
    offlineStore.disconnect(true);
    try {
      const { body } = render(PlaylistDetailV2, { props: { id: 42 } });
      const buttons = body.match(/<button[^>]*data-row-main[^>]*>/g) ?? [];
      expect(buttons).toHaveLength(2);
      expect(buttons[0]).toContain('disabled');
      expect(buttons[0]).toContain('title="Not downloaded"');
      expect(buttons[1]).not.toContain('disabled');
      expect(body).toContain('Nightcall');
      expect(body).toContain('Midnight City');
      const labels = capturedMenus.map((menu) => menu.groups.flat().map((action) => action.label));
      for (const action of ['Play', 'Play next', 'Add to queue']) {
        expect(labels[0]).not.toContain(action);
        expect(labels[1]).toContain(action);
      }
    } finally {
      offlineStore.disconnect(false);
    }
  });
});

describe('PlaylistDetailV2 error state', () => {
  it('renders loading spinner before playlists have loaded when there is no error', () => {
    mockPlaylistsState.byId = new Map();
    mockPlaylistsState.hasLoaded = false;
    mockPlaylistsState.isLoading = false;
    mockPlaylistsState.error = null;

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('role="status"');
    expect(body).toContain('Loading playlist…');
    expect(body).not.toContain('role="alert"');
    expect(body).not.toContain('Playlist not found');
  });

  it('renders LoadErrorState with Retry when initial playlist load fails', () => {
    mockPlaylistsState.byId = new Map();
    mockPlaylistsState.hasLoaded = false;
    mockPlaylistsState.isLoading = false;
    mockPlaylistsState.error = 'Service unavailable';

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load playlist");
    expect(body).toContain('Service unavailable');
    expect(body).toContain('Retry');
    expect(body).not.toContain('Loading playlist…');
    expect(body).not.toContain('Playlist not found');
  });

  it('keeps LoadErrorState visible with Retry disabled while retrying a failed playlist load', () => {
    mockPlaylistsState.byId = new Map();
    mockPlaylistsState.hasLoaded = false;
    mockPlaylistsState.isLoading = true;
    mockPlaylistsState.error = 'Service unavailable';

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load playlist");
    expect(body).toContain('Retry');
    expect(body).toContain('disabled');
    expect(body).not.toContain('Loading playlist…');
  });

  it('renders Playlist not found EmptyState when playlists have loaded and the playlist is missing', () => {
    mockPlaylistsState.byId = new Map();
    mockPlaylistsState.hasLoaded = true;
    mockPlaylistsState.isLoading = false;
    mockPlaylistsState.error = null;

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('Playlist not found');
    expect(body).not.toContain('role="alert"');
    expect(body).not.toContain('Loading playlist…');
  });

  it('renders Playlist not found EmptyState when a silent refresh fails after playlists have loaded', () => {
    mockPlaylistsState.byId = new Map();
    mockPlaylistsState.hasLoaded = true;
    mockPlaylistsState.isLoading = false;
    mockPlaylistsState.error = 'Service unavailable';

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('Playlist not found');
    expect(body).not.toContain('role="alert"');
    expect(body).not.toContain('Loading playlist…');
  });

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

  it('renders EmptyState with Add tracks action when there is no error and the playlist has zero songs', () => {
    mockSongsState.error = null;
    mockSongsState.isLoading = false;
    mockSongsState.songs = [];

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('This playlist is empty');
    expect(body).toContain('Add tracks');
    expect(body).toContain('aria-label="Add tracks"');
    expect(body).not.toContain('Pick Add to playlist…');
    expect(body).not.toContain('role="alert"');
  });

  it('renders Add tracks action on empty synced playlists and toolbar button on populated playlists', () => {
    const emptySynced: LibraryPlaylist = {
      ...testPlaylist,
      id: 98,
      songIds: [],
      addedSongIds: [],
      missingCount: 0,
      source: { type: 'spotifyPlaylist', url: 'https://open.spotify.com/playlist/98' }
    } as unknown as LibraryPlaylist;
    mockPlaylistsState.byId = new Map([[98, emptySynced]]);
    mockSongsState.songs = [];
    mockSongsState.songsById = new Map();

    const { body } = render(PlaylistDetailV2, { props: { id: 98 } });

    expect(body).toContain('Nothing here yet');
    expect(body).toContain('Add tracks');
    expect(body).toContain('aria-label="Add tracks"');
    expect(body).not.toContain('from any track’s ⋯ menu');
  });
});

describe('playlist reorder helpers', () => {
  it('computes reorderable bounds for custom versus synced playlists', () => {
    const custom = { source: null, addedSongIds: [1, 2, 3] };
    const songs = [makeSong(1, 'A'), makeSong(2, 'B'), makeSong(3, 'C')];

    expect(playlistReorderBounds(custom, songs)).toEqual({ start: 0, end: 3 });
    expect(playlistReorderBounds(custom, songs.slice(0, 1))).toBeNull();
    expect(playlistReorderBounds(custom, songs, 2)).toEqual({ start: 0, end: 2 });

    const syncedSource = {
      id: 1,
      name: 'Synced',
      type: 'SpotifyPlaylist',
      url: 'https://open.spotify.com/playlist/1',
      autoSync: true
    } as unknown as LibraryPlaylist['source'];
    const syncedOneAdded = { source: syncedSource, addedSongIds: [3] };
    const syncedTwoAdded = { source: syncedSource, addedSongIds: [2, 3] };
    const syncedNoneAdded = { source: syncedSource, addedSongIds: [] };

    expect(playlistReorderBounds(syncedNoneAdded, songs)).toBeNull();
    expect(playlistReorderBounds(syncedOneAdded, songs)).toBeNull();
    expect(playlistReorderBounds(syncedTwoAdded, songs)).toEqual({ start: 1, end: 3 });
  });

  it('computes move capabilities within reorderable bounds', () => {
    const bounds = { start: 2, end: 5 };
    expect(playlistRowMoveCapabilities(1, bounds)).toEqual({
      canMoveUp: false,
      canMoveDown: false,
      canMoveToTop: false
    });
    expect(playlistRowMoveCapabilities(2, bounds)).toEqual({
      canMoveUp: false,
      canMoveDown: true,
      canMoveToTop: false
    });
    expect(playlistRowMoveCapabilities(3, bounds)).toEqual({
      canMoveUp: true,
      canMoveDown: true,
      canMoveToTop: true
    });
    expect(playlistRowMoveCapabilities(4, bounds)).toEqual({
      canMoveUp: true,
      canMoveDown: false,
      canMoveToTop: true
    });
  });

  it('calculates move-up, move-down, and move-to-top orders while preserving unloaded addedSongIds', () => {
    const custom = { source: null, addedSongIds: [1, 2, 99, 3, 4] };
    const loadedSongs = [makeSong(1, 'A'), makeSong(2, 'B'), makeSong(3, 'C'), makeSong(4, 'D')];
    // Simulate pagination where only the first 3 rows are rendered.
    const bounds = playlistReorderBounds(custom, loadedSongs, 3);

    // Move up: index 2 -> 1
    expect(computePlaylistReorder(custom, loadedSongs, 2, 1, bounds)).toEqual({
      nextDisplayedIds: [1, 3, 2, 4],
      payloadSongIds: [1, 3, 2, 4, 99]
    });

    // Move down: index 0 -> 1
    expect(computePlaylistReorder(custom, loadedSongs, 0, 1, bounds)).toEqual({
      nextDisplayedIds: [2, 1, 3, 4],
      payloadSongIds: [2, 1, 3, 4, 99]
    });

    // Move to top: index 2 -> 0
    expect(computePlaylistReorder(custom, loadedSongs, 2, 0, bounds)).toEqual({
      nextDisplayedIds: [3, 1, 2, 4],
      payloadSongIds: [3, 1, 2, 4, 99]
    });

    // Synced playlist: remote tracks [10, 11] stay untouched; only added tracks + unloaded [88] are sent.
    const synced = {
      source: {
        id: 2,
        name: 'Synced',
        type: 'SpotifyPlaylist',
        url: null,
        autoSync: false
      } as unknown as LibraryPlaylist['source'],
      addedSongIds: [1, 88, 2, 3]
    };
    const syncedSongs = [
      makeSong(10, 'Remote 1'),
      makeSong(11, 'Remote 2'),
      makeSong(1, 'Added 1'),
      makeSong(2, 'Added 2'),
      makeSong(3, 'Added 3')
    ];
    const syncedBounds = playlistReorderBounds(synced, syncedSongs);
    expect(computePlaylistReorder(synced, syncedSongs, 4, 2, syncedBounds)).toEqual({
      nextDisplayedIds: [10, 11, 3, 1, 2],
      payloadSongIds: [3, 1, 2, 88]
    });
  });

  it('formats live move announcements relative to the reorderable slice', () => {
    expect(formatPlaylistMoveAnnouncement('Midnight City', 2, { start: 2, end: 5 })).toBe(
      'Midnight City, moved to 1 of 3'
    );
  });

  it('serializes overlapping reorder requests and rolls back optimistic state on failure', async () => {
    let pending: PendingPlaylistOrder | null = null;
    const onError = vi.fn();
    const calls: number[][] = [];
    let releaseFirst!: () => void;

    const reorderFn = vi.fn((_playlistId: number, songIds: number[]) => {
      calls.push(songIds);
      if (calls.length === 1) {
        return new Promise<void>((resolve) => {
          releaseFirst = resolve;
        });
      }
      return Promise.reject(new Error('Read-only demo account'));
    });

    const queue = createPlaylistReorderQueue(reorderFn, {
      setPending: (next) => {
        pending = next;
      },
      getPending: () => pending,
      onError
    });

    const first = queue.enqueue(42, [2, 1, 3], [2, 1, 3]);
    const second = queue.enqueue(42, [3, 2, 1], [3, 2, 1]);

    // Optimistic state reflects the second move immediately while only the first request is in flight.
    expect(pending).toEqual({ playlistId: 42, songIds: [3, 2, 1] });
    await Promise.resolve();
    expect(calls).toEqual([[2, 1, 3]]);

    const songs = [makeSong(1, 'A'), makeSong(2, 'B'), makeSong(3, 'C')];
    expect(applyPendingOrder(songs, pending, 42).map((s) => s.id)).toEqual([3, 2, 1]);

    releaseFirst();
    await first;
    // Second request ran after first completed, failed, rolled back pendingOrder, and reported error.
    await second;

    expect(calls).toEqual([
      [2, 1, 3],
      [3, 2, 1]
    ]);
    expect(pending).toBeNull();
    expect(onError).toHaveBeenCalledTimes(1);
    expect(applyPendingOrder(songs, pending, 42).map((s) => s.id)).toEqual([1, 2, 3]);
  });
});

describe('PlaylistDetailV2 and TrackRowMenu reorder UI', () => {
  it('renders keyboard-accessible drag handles for reorderable rows and omits move items from TrackRowMenu', () => {
    const songs = [makeSong(1, 'Nightcall'), makeSong(2, 'Midnight City'), makeSong(3, '1979')];
    mockSongsState.songs = songs;
    mockSongsState.songsById = new Map(songs.map((s) => [s.id, s]));

    const { body } = render(PlaylistDetailV2, { props: { id: 42 } });

    expect(body).toContain('data-playlist-handle="0"');
    expect(body).toContain('data-playlist-handle="1"');
    expect(body).toContain('data-playlist-handle="2"');
    expect(body).toContain('aria-label="Reorder Nightcall"');
    expect(body).toContain('id="mh-playlist-reorder-hint"');

    // TrackRowMenu stays within its 3-group limit without redundant move items or View timeline.
    for (const menu of capturedMenus) {
      expect(menu.groups.length).toBeLessThanOrEqual(3);
      const labels = menu.groups.flat().map((a) => a.label);
      expect(labels).toContain('Share…');
      expect(labels).not.toContain('Share link…');
      expect(labels).not.toContain('Send to…');
      expect(labels).not.toContain('Share with a friend…');
      expect(labels).not.toContain('View timeline');
      expect(labels).not.toContain('Move up');
      expect(labels).not.toContain('Move down');
      expect(labels).not.toContain('Move to top');
    }
  });

  it('omits drag handles on synced rows and enables them only for Added here rows when at least two exist', () => {
    const syncedPlaylist: LibraryPlaylist = {
      ...testPlaylist,
      id: 99,
      songIds: [10, 11, 1, 2],
      addedSongIds: [1, 2],
      source: { type: 'Spotify', url: 'https://open.spotify.com/playlist/99' }
    } as unknown as LibraryPlaylist;
    const songs = [
      makeSong(10, 'Synced One'),
      makeSong(11, 'Synced Two'),
      makeSong(1, 'Added One'),
      makeSong(2, 'Added Two')
    ];
    mockPlaylistsState.byId = new Map([[99, syncedPlaylist]]);
    mockSongsState.songs = songs;
    mockSongsState.songsById = new Map(songs.map((s) => [s.id, s]));

    const { body } = render(PlaylistDetailV2, { props: { id: 99 } });

    expect(body).not.toContain('data-playlist-handle="0"');
    expect(body).not.toContain('data-playlist-handle="1"');
    expect(body).toContain('data-playlist-handle="2"');
    expect(body).toContain('data-playlist-handle="3"');
  });

  it('renders search and sort controls for populated playlists and omits them when empty', () => {
    const emptyBody = render(PlaylistDetailV2, { props: { id: 42 } }).body;
    expect(emptyBody).not.toContain('data-playlist-controls');
    expect(emptyBody).not.toContain('aria-label="Search playlist"');

    const songs = [makeSong(1, 'Zebra'), makeSong(2, 'Alpha')];
    mockSongsState.songs = songs;
    mockSongsState.songsById = new Map(songs.map((s) => [s.id, s]));

    const populatedBody = render(PlaylistDetailV2, { props: { id: 42 } }).body;
    expect(populatedBody).toContain('data-playlist-controls');
    expect(populatedBody).toContain('aria-label="Search playlist"');
    expect(populatedBody).toContain('data-playlist-sort-trigger');
    expect(populatedBody).toContain('aria-label="Custom order, Sort tracks"');
    expect(populatedBody).toContain('Custom order');
    expect(populatedBody).not.toContain('data-playlist-reorder-paused');
  });

  it('applies persisted non-custom sort, hides drag handles and Added here divider, and shows reset indicator', () => {
    const syncedPlaylist: LibraryPlaylist = {
      ...testPlaylist,
      id: 99,
      songIds: [10, 11, 1, 2],
      addedSongIds: [1, 2],
      source: { type: 'Spotify', url: 'https://open.spotify.com/playlist/99' }
    } as unknown as LibraryPlaylist;
    const songs = [
      makeSong(10, 'Zebra'),
      makeSong(11, 'Middle'),
      makeSong(1, 'Beta'),
      makeSong(2, 'Alpha')
    ];
    mockPlaylistsState.byId = new Map([[99, syncedPlaylist]]);
    mockSongsState.songs = songs;
    mockSongsState.songsById = new Map(songs.map((s) => [s.id, s]));
    playlistSortPrefs.set(99, { key: 'title', dir: 'asc' });

    const { body } = render(PlaylistDetailV2, { props: { id: 99 } });

    const sortTriggerMatch = body.match(
      /<button\b[^>]*data-playlist-sort-trigger[^>]*>[\s\S]*?<\/button>/
    );
    expect(sortTriggerMatch).not.toBeNull();
    expect(sortTriggerMatch![0]).toContain('aria-label="Title, ascending, Sort tracks"');
    expect(sortTriggerMatch![0]).toContain('Title');
    expect(sortTriggerMatch![0]).toContain('<span aria-hidden="true">↑</span>');
    expect(body).toContain('data-playlist-reorder-paused');
    expect(body).toContain('Reset to Custom order');
    expect(body).not.toContain('data-playlist-handle=');
    expect(body).not.toContain('Added here');
    expect(body.indexOf('data-playlist-song-id="2"')).toBeLessThan(
      body.indexOf('data-playlist-song-id="1"')
    );
    expect(body.indexOf('data-playlist-song-id="1"')).toBeLessThan(
      body.indexOf('data-playlist-song-id="11"')
    );
    expect(body.indexOf('data-playlist-song-id="11"')).toBeLessThan(
      body.indexOf('data-playlist-song-id="10"')
    );
  });

  it('keeps TrackRowMenu at 3 groups with Share… and destructive removal last', () => {
    const onremove = vi.fn();

    const { body } = render(TrackRowMenu, {
      props: {
        song: makeSong(2, 'Midnight City'),
        onplay: vi.fn(),
        onremove
      }
    });

    expect(body).toContain('aria-label="More for Midnight City"');
    expect(capturedMenus).toHaveLength(1);
    const groups = capturedMenus[0].groups;
    expect(groups).toHaveLength(3);

    const labels = groups.flat().map((action) => action.label);
    expect(labels).toContain('Play');
    expect(labels).toContain('Share…');
    expect(labels).not.toContain('Share link…');
    expect(labels).not.toContain('Send to…');
    expect(labels).not.toContain('Share with a friend…');
    expect(labels).not.toContain('View timeline');
    expect(labels).not.toContain('Move up');
    expect(labels).not.toContain('Move down');
    expect(labels).not.toContain('Move to top');

    const lastGroup = groups[2];
    expect(lastGroup.map((a) => a.label)).toEqual([
      'Song info',
      'Share…',
      'Remove from playlist',
      'Report wrong download…'
    ]);
    expect(lastGroup[2].destructive).toBe(true);
    expect(lastGroup[3].destructive).toBe(true);
    lastGroup[2].run();
    expect(onremove).toHaveBeenCalledTimes(1);
  });
});
