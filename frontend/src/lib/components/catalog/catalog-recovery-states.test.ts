import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { CatalogAlbum, CatalogArtistProfile } from '#lib/api-client.ts';
import type { CatalogLoad } from '#lib/catalog-page.svelte.ts';

const mockLoadState: {
  state: CatalogLoad<unknown>;
  refreshing: boolean;
  refreshError: string | null;
  retry: ReturnType<typeof vi.fn>;
  refresh: ReturnType<typeof vi.fn>;
} = {
  state: { status: 'loading' },
  refreshing: false,
  refreshError: null,
  retry: vi.fn(),
  refresh: vi.fn(() => Promise.resolve())
};

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  afterNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn()
}));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/catalog/artist/399'),
    data: {
      user: {
        id: 'u1',
        email: 'owner@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: ['DownloadMusic']
      }
    }
  }
}));
vi.mock('#lib/catalog-page.svelte.ts', () => ({
  loadCatalog: () => mockLoadState
}));

const { default: CatalogArtistPage } = await import('./CatalogArtistPage.svelte');
const { default: CatalogAlbumPage } = await import('./CatalogAlbumPage.svelte');

const sampleArtist: CatalogArtistProfile = {
  deezerId: '399',
  name: 'Radiohead',
  pictureUrl: null,
  fans: 5_000_000,
  albumCount: 9,
  topTracks: [
    {
      deezerId: 't1',
      title: 'Creep',
      artist: 'Radiohead',
      artistId: '399',
      album: 'Pablo Honey',
      albumId: 'a1',
      coverUrl: null,
      durationMs: 238_000,
      explicit: false,
      hasPreview: false,
      wishlistStatus: null,
      disc: 1,
      position: 2
    }
  ],
  releases: [],
  releasesUnavailable: true
};

const sampleAlbum: CatalogAlbum = {
  deezerId: 'a1',
  title: 'Pablo Honey',
  artist: 'Radiohead',
  artistId: '399',
  coverUrl: null,
  releaseDate: '1993-02-22',
  kind: 'album',
  explicit: false,
  tracks: []
};

describe('CatalogArtistPage recovery actions', () => {
  beforeEach(() => {
    mockLoadState.state = { status: 'loading' };
    mockLoadState.refreshing = false;
    mockLoadState.refreshError = null;
    mockLoadState.retry.mockReset();
    mockLoadState.refresh.mockReset();
  });

  it('renders LoadErrorState banner for releasesUnavailable while keeping hero and Popular mounted', () => {
    mockLoadState.state = { status: 'ready', data: sampleArtist };
    mockLoadState.refreshing = true;
    mockLoadState.refreshError = 'The catalog is not answering right now.';

    const { body } = render(CatalogArtistPage, { props: { id: '399' } });

    expect(body).toContain('Radiohead');
    expect(body).toContain('Popular');
    expect(body).toContain('Creep');
    expect(body).toContain('role="alert"');
    expect(body).toContain('Could not load releases');
    expect(body).toContain('The catalog is not answering right now.');
    expect(body).toContain('Retry');
    const retry = body.match(/<button\b[^>]*>(?=(?:(?!<\/button>)[\s\S])*Retry)/)?.[0];
    expect(retry).toContain('aria-busy="true"');
  });
});

describe('CatalogAlbumPage recovery actions', () => {
  beforeEach(() => {
    mockLoadState.state = { status: 'loading' };
    mockLoadState.refreshing = false;
    mockLoadState.refreshError = null;
    mockLoadState.retry.mockReset();
    mockLoadState.refresh.mockReset();
  });

  it('offers Retry and Browse Discover without View artist when artistId is missing', () => {
    mockLoadState.state = { status: 'ready', data: { ...sampleAlbum, artistId: null } };

    const { body } = render(CatalogAlbumPage, { props: { id: 'a1' } });

    expect(body).toContain('No tracks listed');
    expect(body).not.toContain('View artist');
    expect(body).toContain('Retry');
    expect(body).toContain('Browse Discover');
    expect(body).toContain('href="/discover"');
  });
});
