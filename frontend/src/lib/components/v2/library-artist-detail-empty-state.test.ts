import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { AlbumStatusInfo, AlbumSummary, ApiSong } from '#lib/api-client.ts';

const mockSongsState = {
  songs: [] as ApiSong[],
  builtSongs: [] as ApiSong[],
  songsById: new Map<number, ApiSong>(),
  albums: [] as AlbumSummary[],
  leadArtistGroups: [] as unknown[],
  isLoading: false,
  hasLoaded: true,
  loaded: true,
  error: null as string | null,
  grantors: [] as unknown[],
  likedAtOf: () => null as string | null,
  playStatsOf: () => ({ playCount: 0, lastPlayedAtUtc: null as string | null }),
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  startLive: vi.fn(),
  stopLive: vi.fn()
};

const mockPage = {
  url: new URL('http://localhost/library?artist=Radiohead'),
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

const { default: LibraryArtistDetailV2 } = await import('./LibraryArtistDetailV2.svelte');

function makeSong(overrides: Partial<ApiSong>): ApiSong {
  return {
    id: 1,
    title: 'Paranoid Android',
    artist: 'Radiohead',
    albumArtist: 'Radiohead',
    album: 'OK Computer',
    isBuilt: true,
    enrichmentStatus: 'Complete',
    releaseClassification: 'Released',
    ...overrides
  } as ApiSong;
}

function baseProps(overrides: Record<string, unknown> = {}) {
  return {
    artistName: 'Radiohead',
    scopedAlbums: [] as AlbumSummary[],
    albumStatuses: new Map<string, AlbumStatusInfo>(),
    albumFilterLoading: false,
    albumFilterError: false,
    albumFilterRetrying: false,
    onRetryAlbumFilter: vi.fn(),
    albumSort: 'recent' as const,
    onAlbumSortChange: vi.fn(),
    unreleasedOnly: true,
    onUnreleasedOnlyChange: vi.fn(),
    unreleasedActive: true,
    canFilterUnreleased: true,
    unreleasedDetail: '3 confirmed by a community tracker',
    unreleasedCount: 3,
    isLoading: false,
    libraryPending: false,
    ...overrides
  };
}

describe('LibraryArtistDetailV2 filter-aware ownership and empty state', () => {
  beforeEach(() => {
    mockPage.url = new URL('http://localhost/library?artist=Radiohead');
    mockPage.data.user = {
      id: 'u1',
      email: 'owner@example.com',
      role: 'Admin',
      isAdmin: true,
      capabilities: ['DownloadMusic']
    };
    mockSongsState.songs = [];
    mockSongsState.builtSongs = [];
    mockSongsState.albums = [];
    mockSongsState.isLoading = false;
    mockSongsState.hasLoaded = true;
    mockSongsState.loaded = true;
    mockSongsState.error = null;
  });

  it('shows filtered metadata and In your library empty state for an admin on an owned artist with zero unreleased tracks', () => {
    const ownedTrack = makeSong({ id: 1, albumArtist: 'Radiohead', artist: 'Radiohead' });
    mockSongsState.songs = [ownedTrack];
    mockSongsState.builtSongs = [ownedTrack];

    const { body } = render(LibraryArtistDetailV2, { props: baseProps() });

    expect(body).toContain('0 albums · 0 tracks · Unreleased only');
    expect(body).not.toContain('Not in your library yet');
    expect(body).toContain('In your library');
    expect(body).toContain('No unreleased releases for this artist');
    expect(body).toContain(
      'Radiohead has releases in your library, but none match Unreleased only.'
    );
    expect(body).toContain('Show all releases');
  });

  it('shows Albums empty state with Show all releases for a non-admin on an owned artist with zero unreleased tracks', () => {
    mockPage.data.user = {
      id: 'u2',
      email: 'friend@example.com',
      role: 'User',
      isAdmin: false,
      capabilities: []
    };
    const ownedTrack = makeSong({ id: 2, albumArtist: 'Radiohead', artist: 'Radiohead' });
    mockSongsState.songs = [ownedTrack];
    mockSongsState.builtSongs = [ownedTrack];

    const { body } = render(LibraryArtistDetailV2, { props: baseProps() });

    expect(body).toContain('0 albums · 0 tracks · Unreleased only');
    expect(body).not.toContain('Not in your library yet');
    expect(body).toContain('Albums');
    expect(body).toContain('No unreleased releases for this artist');
    expect(body).toContain('Show all releases');
  });

  it('recognizes ownership when the artist appears only as a discrete credited artist on a track', () => {
    const collabTrack = makeSong({
      id: 3,
      albumArtist: 'Various Artists',
      artist: 'Thom Yorke; Radiohead',
      artists: 'Thom Yorke; Radiohead'
    });
    mockSongsState.songs = [collabTrack];
    mockSongsState.builtSongs = [collabTrack];

    const { body } = render(LibraryArtistDetailV2, { props: baseProps() });

    expect(body).not.toContain('Not in your library yet');
    expect(body).toContain('No unreleased releases for this artist');
    expect(body).toContain('Show all releases');
  });

  it('keeps Not in your library yet and hides the library grid for an admin on an unowned followed artist', () => {
    const otherArtistTrack = makeSong({
      id: 4,
      albumArtist: 'Kanye West',
      artist: 'Kanye West',
      releaseClassification: 'Unreleased'
    });
    mockSongsState.songs = [otherArtistTrack];
    mockSongsState.builtSongs = [otherArtistTrack];

    const { body } = render(LibraryArtistDetailV2, { props: baseProps() });

    expect(body).toContain('Not in your library yet');
    expect(body).not.toContain('In your library');
    expect(body).not.toContain('No unreleased releases for this artist');
  });
});
