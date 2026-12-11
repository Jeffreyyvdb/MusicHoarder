import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type {
  LibraryCollectionItem,
  LibraryPinnedItem,
  LibraryViewMode
} from '#lib/library-feed.ts';

let mockViewMode: LibraryViewMode = 'grid';

const mockPinned: LibraryPinnedItem[] = [
  {
    kind: 'pinned-liked',
    id: 'pinned:liked',
    title: 'Liked Songs',
    subtitle: 'Playlist · 12 songs',
    href: '/tracks?f=mh-liked',
    trackCount: 12,
    pinned: true,
    searchTerms: ['liked', 'songs']
  }
];

const mockItems: LibraryCollectionItem[] = [
  {
    kind: 'album',
    id: 'album:mac-miller/circles',
    title: 'Circles',
    subtitle: 'Album · Mac Miller',
    href: '/library?album=mac-miller%2Fcircles',
    isSynced: false,
    hasLocal: true,
    lastPlayedAtMs: 0,
    addedAtMs: 1_700_000_000_000,
    searchTerms: ['circles', 'mac', 'miller'],
    album: {
      key: 'mac-miller/circles',
      folderKeys: ['mac-miller/circles'],
      nameKey: 'mac miller::circles',
      title: 'Circles',
      artist: 'Mac Miller',
      year: 2020,
      trackCount: 12,
      durationSeconds: 2900,
      byteSize: 120_000_000,
      genre: null,
      label: null,
      catalogNumber: null,
      upc: null,
      releaseDate: null,
      musicBrainzReleaseId: null,
      coverSongId: null,
      addedAtUtc: null,
      playCount: 0,
      trackIds: [],
      coverUrl: null,
      songs: []
    }
  }
];

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn(), replaceState: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/library'),
    data: {
      user: { id: 'u1', email: 'user@example.com', role: 'User', isAdmin: false, capabilities: [] }
    }
  }
}));
vi.mock('#lib/library-feed.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/library-feed.ts')>()),
  readLibraryViewMode: () => mockViewMode,
  writeLibraryViewMode: vi.fn(),
  readLibrarySort: () => 'recent' as const,
  writeLibrarySort: vi.fn()
}));
vi.mock('#lib/stores/library-feed.svelte.ts', () => ({
  libraryFeedStore: {
    feedFor: () => ({
      pinned: mockPinned,
      items: mockItems,
      localTrackCount: 0,
      localNeedsReviewCount: 0,
      likedCount: 12,
      hasSynced: false
    })
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    songs: [],
    songsById: new Map(),
    albums: [],
    leadArtistGroups: [],
    trackListSongs: [],
    builtSongs: [],
    isLoading: false,
    loaded: true,
    error: null,
    likedAtOf: () => null,
    loadSongs: vi.fn()
  }
}));
vi.mock('#lib/stores/playlists.svelte.ts', () => ({
  playlistsStore: {
    playlists: [],
    error: null,
    hasLoaded: true,
    revalidate: vi.fn(),
    load: vi.fn(),
    create: vi.fn()
  }
}));
vi.mock('#lib/components/v2/PlaylistNameSheet.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/v2/PlaylistCover.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/file-browser/Cover.svelte', () => ({ default: () => {} }));

const { default: YourLibraryV2 } = await import('./YourLibraryV2.svelte');

describe('YourLibraryV2 overflow menu button accessibility', () => {
  it('renders More actions buttons on pinned and collection tiles in grid view', () => {
    mockViewMode = 'grid';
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

  it('renders More actions buttons on pinned and collection rows in list view', () => {
    mockViewMode = 'list';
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
  });
});
