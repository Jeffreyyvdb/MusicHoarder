import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { LibraryCollectionItem, LibraryPinnedItem } from '#lib/library-feed.ts';

let mockIsMobile = true;
const capturedButtonOnclick = new Map<string, () => void>();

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
  },
  {
    kind: 'album',
    id: 'album:frank-ocean/blonde',
    title: 'Blonde',
    subtitle: 'Album · Frank Ocean',
    href: '/library?album=frank-ocean%2Fblonde',
    isSynced: false,
    hasLocal: true,
    lastPlayedAtMs: 0,
    addedAtMs: 1_699_000_000_000,
    searchTerms: ['blonde', 'frank', 'ocean'],
    album: {
      key: 'frank-ocean/blonde',
      folderKeys: ['frank-ocean/blonde'],
      nameKey: 'frank ocean::blonde',
      title: 'Blonde',
      artist: 'Frank Ocean',
      year: 2016,
      trackCount: 17,
      durationSeconds: 3600,
      byteSize: 150_000_000,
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
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mockIsMobile;
    }
  }
}));
vi.mock('#lib/components/ui/button/index.ts', () => ({
  Button: (
    renderer: unknown,
    props?: {
      'aria-label'?: string;
      'aria-expanded'?: boolean;
      'aria-controls'?: string;
      'aria-pressed'?: boolean;
      onclick?: () => void;
      children?: (r: unknown) => void;
    }
  ) => {
    const label = props?.['aria-label'];
    if (label && props?.onclick) {
      capturedButtonOnclick.set(label, props.onclick);
    }
    const out = renderer as { push: (s: string) => void };
    const expandedAttr =
      props?.['aria-expanded'] !== undefined
        ? ` aria-expanded="${String(props['aria-expanded'])}"`
        : '';
    const controlsAttr =
      props?.['aria-controls'] !== undefined ? ` aria-controls="${props['aria-controls']}"` : '';
    const pressedAttr =
      props?.['aria-pressed'] !== undefined
        ? ` aria-pressed="${String(props['aria-pressed'])}"`
        : '';
    const labelAttr = label ? ` aria-label="${label}"` : '';
    out.push(`<button type="button"${labelAttr}${expandedAttr}${controlsAttr}${pressedAttr}>`);
    props?.children?.(renderer);
    out.push('</button>');
  }
}));
vi.mock('#lib/library-feed.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/library-feed.ts')>()),
  readLibraryViewMode: () => 'list' as const,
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

import YourLibraryV2, { setRememberedLibraryQuery } from './YourLibraryV2.svelte';

describe('YourLibraryV2 compact search state persistence', () => {
  beforeEach(() => {
    mockIsMobile = true;
    capturedButtonOnclick.clear();
    setRememberedLibraryQuery('');
  });

  afterEach(() => {
    setRememberedLibraryQuery('');
  });

  it('keeps compact search collapsed when rememberedQuery is empty', () => {
    const { body } = render(YourLibraryV2);

    expect(body).toContain(
      '<button type="button" aria-label="Search library" aria-expanded="false">'
    );
    expect(body).not.toContain('aria-label="Close search"');
    expect(body).not.toContain('aria-label="Search in Your Library"');
    expect(body).toContain('Circles');
    expect(body).toContain('Blonde');
  });

  it('opens compact search on remount when rememberedQuery is non-empty', () => {
    setRememberedLibraryQuery('circles');

    const { body } = render(YourLibraryV2);

    const searchInputMatch = body.match(/<input\b[^>]*aria-label="Search in Your Library"[^>]*>/);
    expect(searchInputMatch).not.toBeNull();
    const idMatch = searchInputMatch![0].match(/\bid="([^"]+)"/);
    expect(idMatch).not.toBeNull();
    const searchFieldId = idMatch![1];

    expect(body).toContain(
      `<button type="button" aria-label="Search library" aria-expanded="true" aria-controls="${searchFieldId}">`
    );
    expect(body).not.toContain('aria-label="Close search"');
    expect(body).toContain('aria-label="Search in Your Library"');
    expect(body).toContain('value="circles"');
    expect(body).toContain('Circles');
    expect(body).not.toContain('Blonde');
  });

  it('does not force compact search open for a whitespace-only rememberedQuery', () => {
    setRememberedLibraryQuery('   \t  ');

    const { body } = render(YourLibraryV2);

    expect(body).toContain(
      '<button type="button" aria-label="Search library" aria-expanded="false">'
    );
    expect(body).not.toContain('aria-label="Close search"');
    expect(body).not.toContain('aria-label="Search in Your Library"');
    expect(body).toContain('Circles');
    expect(body).toContain('Blonde');
  });

  it('clears the remembered query and collapses compact search when toggleSearch closes it', () => {
    setRememberedLibraryQuery('circles');

    const openRender = render(YourLibraryV2);
    expect(openRender.body).toContain('aria-label="Search library" aria-expanded="true"');

    const closeSearch = capturedButtonOnclick.get('Search library');
    expect(closeSearch).toBeTypeOf('function');
    closeSearch!();

    capturedButtonOnclick.clear();
    const afterCloseRender = render(YourLibraryV2);

    expect(afterCloseRender.body).toContain(
      '<button type="button" aria-label="Search library" aria-expanded="false">'
    );
    expect(afterCloseRender.body).not.toContain('aria-controls=');
    expect(afterCloseRender.body).not.toContain('aria-label="Search in Your Library"');
    expect(afterCloseRender.body).toContain('Circles');
    expect(afterCloseRender.body).toContain('Blonde');
  });

  it('always renders the search field without a compact toggle button on desktop', () => {
    mockIsMobile = false;
    setRememberedLibraryQuery('');

    const { body } = render(YourLibraryV2);

    expect(body).toContain('aria-label="Search in Your Library"');
    expect(body).not.toContain('aria-label="Search library"');
    expect(body).not.toContain('aria-label="Close search"');
  });

  it('syncs searchOpen when entering compact layout with an active query so clearing keeps the field open', () => {
    const source = readFileSync(join(import.meta.dirname, 'YourLibraryV2.svelte'), 'utf8');
    expect(source).toContain('const compactSearchOpen = $derived(searchOpen || hasActiveQuery);');
    expect(source).toMatch(
      /\$effect\(\(\) => \{\s*if \(compact && hasActiveQuery\) searchOpen = true;\s*\}\);/
    );
  });
});
