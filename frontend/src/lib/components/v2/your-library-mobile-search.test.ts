import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { LibraryCollectionItem, LibraryPinnedItem } from '#lib/library-feed.ts';
import { albumItem, likedPin } from '#lib/testing/your-library.ts';

let mockIsMobile = true;
const capturedButtonOnclick = new Map<string, () => void>();

const mockPinned: LibraryPinnedItem[] = [likedPin];

const mockItems: LibraryCollectionItem[] = [
  albumItem('Mac Miller', 'Circles'),
  albumItem('Frank Ocean', 'Blonde')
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
});
