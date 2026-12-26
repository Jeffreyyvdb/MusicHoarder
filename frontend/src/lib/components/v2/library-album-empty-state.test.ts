import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';

const mockSongsState = {
  songs: [] as unknown[],
  songsById: new Map(),
  albums: [] as unknown[],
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

const mockUrl = new URL('http://localhost/library?album=missing%3A%3Aalbum');

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  afterNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn()
}));
vi.mock('$app/state', async () => {
  const { ADMIN, testPage } = await import('#lib/testing/test-page.ts');
  const page = testPage('/library?album=missing%3A%3Aalbum', { ...ADMIN, capabilities: [] });
  page.url = mockUrl;
  return { page };
});
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));

const { default: AlbumPage } = await import('#lib/components/file-browser/AlbumPage.svelte');

vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (
    renderer: unknown,
    props: {
      active?: boolean;
      children?: (r: unknown, component: typeof AlbumPage) => void;
    }
  ) => {
    if (props.active && props.children) {
      props.children(renderer, AlbumPage);
    }
  }
}));

const { default: LibraryAlbumsViewV2 } = await import('./LibraryAlbumsViewV2.svelte');

describe('LibraryAlbumsViewV2 album route on empty library', () => {
  it('renders Album not found and Back to all albums when songsStore is loaded with zero songs', () => {
    mockSongsState.loaded = true;
    mockSongsState.hasLoaded = true;
    mockSongsState.isLoading = false;
    mockSongsState.error = null;
    mockSongsState.songs = [];

    const { body } = render(LibraryAlbumsViewV2);

    expect(body).toContain('Album not found in your library.');
    expect(body).toContain('Back to all albums');
    expect(body).not.toContain('Loading album…');
  });

  it('keeps showing Loading album while the initial library load is still pending', () => {
    mockSongsState.loaded = false;
    mockSongsState.hasLoaded = false;
    mockSongsState.isLoading = false;
    mockSongsState.error = null;
    mockSongsState.songs = [];

    const { body } = render(LibraryAlbumsViewV2);

    expect(body).toContain('Loading album…');
    expect(body).not.toContain('Album not found in your library.');
  });
});
