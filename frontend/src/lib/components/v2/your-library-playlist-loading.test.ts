import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type {
  LibraryCollectionItem,
  LibraryPinnedItem,
  LibraryViewMode
} from '#lib/library-feed.ts';
import { albumItem, likedPin } from '#lib/testing/your-library.ts';

let mockViewMode: LibraryViewMode = 'list';
let mockHasSynced = false;
let mockLikedCount = 0;
let mockPinned: LibraryPinnedItem[] = [];
let mockItems: LibraryCollectionItem[] = [];

const { mockPage, mockSongsStore, mockPlaylistsStore } = vi.hoisted(() => ({
  mockPage: {
    url: new URL('http://localhost/library?filter=playlists'),
    data: {
      user: { id: 'u1', email: 'user@example.com', role: 'User', isAdmin: false, capabilities: [] }
    }
  },
  mockSongsStore: {
    songs: [],
    songsById: new Map(),
    albums: [],
    leadArtistGroups: [],
    trackListSongs: [],
    builtSongs: [],
    isLoading: false,
    loaded: true,
    error: null as string | null,
    likedAtOf: () => null,
    loadSongs: vi.fn()
  },
  mockPlaylistsStore: {
    playlists: [] as unknown[],
    isLoading: true,
    hasLoaded: false,
    error: null as string | null,
    revalidate: vi.fn(),
    load: vi.fn(),
    create: vi.fn()
  }
}));

const circles = albumItem('Mac Miller', 'Circles');

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn(), replaceState: vi.fn() }));
vi.mock('$app/state', () => ({ page: mockPage }));
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    readonly current = false;
  }
}));
vi.mock('#lib/library-feed.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/library-feed.ts')>()),
  readLibraryViewMode: () => mockViewMode,
  writeLibraryViewMode: vi.fn(),
  readLibrarySort: () => 'recents' as const,
  writeLibrarySort: vi.fn()
}));
vi.mock('#lib/stores/library-feed.svelte.ts', () => ({
  libraryFeedStore: {
    feedFor: () => ({
      pinned: mockPinned,
      items: mockItems,
      localTrackCount: 0,
      localNeedsReviewCount: 0,
      likedCount: mockLikedCount,
      hasSynced: mockHasSynced
    })
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsStore
}));
vi.mock('#lib/stores/playlists.svelte.ts', () => ({
  playlistsStore: mockPlaylistsStore
}));
vi.mock('#lib/components/v2/PlaylistNameSheet.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/v2/PlaylistCover.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/file-browser/Cover.svelte', () => ({ default: () => {} }));

import YourLibraryV2, { setRememberedLibraryQuery } from './YourLibraryV2.svelte';

describe('YourLibraryV2 playlist loading and error states', () => {
  beforeEach(() => {
    mockViewMode = 'list';
    mockHasSynced = false;
    mockLikedCount = 0;
    mockPinned = [];
    mockItems = [circles];
    mockPage.url = new URL('http://localhost/library?filter=playlists');
    mockSongsStore.isLoading = false;
    mockSongsStore.loaded = true;
    mockSongsStore.error = null;
    mockPlaylistsStore.playlists = [];
    mockPlaylistsStore.isLoading = true;
    mockPlaylistsStore.hasLoaded = false;
    mockPlaylistsStore.error = null;
    setRememberedLibraryQuery('');
  });

  it('renders list skeleton rows in SkeletonRegion and hides No playlists yet while playlists load', () => {
    mockViewMode = 'list';

    const { body } = render(YourLibraryV2);

    expect(body).toContain('data-slot="skeleton-region"');
    expect(body).toContain('role="status"');
    expect(body).toContain('aria-busy="true"');
    expect(body).toContain('Loading playlists…');
    expect(body).toContain('size-14 shrink-0 rounded-[6px]');
    expect(body).toContain('motion-reduce:animate-none');
    expect(body).not.toContain('No playlists yet');
  });

  it('renders loading skeleton for synced filter while playlists have not loaded', () => {
    mockHasSynced = true;
    mockPage.url = new URL('http://localhost/library?filter=synced');

    const { body } = render(YourLibraryV2);

    expect(body).toContain('data-slot="skeleton-region"');
    expect(body).toContain('Loading synced playlists…');
    expect(body).not.toContain('No synced yet');
  });

  it('does not block All view when songs are loaded and playlists are still pending', () => {
    mockPage.url = new URL('http://localhost/library');

    const { body } = render(YourLibraryV2);

    expect(body).not.toContain('data-slot="skeleton-region"');
    expect(body).toContain('Circles');
  });

  it('shows No playlists yet once playlistsStore.hasLoaded is true with zero playlists', () => {
    mockPlaylistsStore.isLoading = false;
    mockPlaylistsStore.hasLoaded = true;
    mockPlaylistsStore.error = null;

    const { body } = render(YourLibraryV2);

    expect(body).not.toContain('data-slot="skeleton-region"');
    expect(body).toContain('No playlists yet');
  });

  it('shows the retryable playlists error banner and suppresses No playlists yet when playlist fetch fails', () => {
    mockPlaylistsStore.isLoading = false;
    mockPlaylistsStore.hasLoaded = false;
    mockPlaylistsStore.error = 'Server unavailable';

    const { body } = render(YourLibraryV2);

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load your playlists. Server unavailable");
    expect(body).toContain('Retry');
    expect(body).not.toContain('data-slot="skeleton-region"');
    expect(body).not.toContain('No playlists yet');
  });
});

describe('YourLibraryV2 overflow menu button accessibility', () => {
  beforeEach(() => {
    mockViewMode = 'grid';
    mockHasSynced = false;
    mockLikedCount = 12;
    mockPinned = [likedPin];
    mockItems = [circles];
    mockPage.url = new URL('http://localhost/library');
    mockSongsStore.isLoading = false;
    mockSongsStore.loaded = true;
    mockSongsStore.error = null;
    mockPlaylistsStore.playlists = [];
    mockPlaylistsStore.isLoading = false;
    mockPlaylistsStore.hasLoaded = true;
    mockPlaylistsStore.error = null;
    setRememberedLibraryQuery('');
  });

  it('renders More actions buttons on pinned and collection tiles in grid view', () => {
    const rendered = render(YourLibraryV2);

    for (const title of ['Liked Songs', 'Circles']) {
      const match = rendered.body.match(
        new RegExp(`<button[^>]*aria-label="More actions for ${title}"[^>]*>`)
      );
      expect(match, `expected More actions button for ${title}`).not.toBeNull();
      expect(match?.[0]).toContain('aria-haspopup="menu"');
      expect(match?.[0]).toContain('aria-expanded="false"');
      expect(match?.[0]).toContain('size-9');
      expect(match?.[0]).not.toContain('pointer-coarse:hidden');
    }

    // Buttons must be siblings of <a>, never nested inside <a>.
    const anchors = rendered.body.match(/<a\b[^>]*>[\s\S]*?<\/a>/g) ?? [];
    expect(anchors.length).toBeGreaterThanOrEqual(2);
    for (const anchor of anchors) {
      expect(anchor).not.toContain('<button');
      expect(anchor).not.toContain('More actions for');
    }
  });
});
