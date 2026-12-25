import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong } from '#lib/api-client.ts';
import type { RowAction } from '#lib/components/ui/row-action-menu/index.ts';

const mockPage = vi.hoisted(() => ({
  url: new URL('http://localhost/library'),
  data: {
    user: {
      id: 'owner-1',
      email: 'owner@example.com',
      role: 'Admin',
      isAdmin: true,
      capabilities: ['ManageOwnShares']
    } as Record<string, unknown>
  }
}));

const mockDownloads = vi.hoisted(() => ({
  available: false,
  library: { waitsForWifi: false },
  stateOf: vi.fn<() => 'queued' | 'downloading' | 'ready' | 'failed' | null>(() => null),
  keepSong: vi.fn(),
  removeSong: vi.fn(),
  sizeOf: vi.fn(() => 0)
}));

type CapturedBottomSheet = {
  open?: boolean;
  nested?: boolean;
  class?: string;
  title?: string;
  onCloseAutoFocus?: (e: Event) => void;
};

type CapturedMenu = {
  groups: RowAction[][];
};

const capturedSheets: CapturedBottomSheet[] = [];
const capturedMenus: CapturedMenu[] = [];

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({ page: mockPage }));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({ downloadsStore: mockDownloads }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    likedAtOf: () => null,
    toggleLike: vi.fn()
  }
}));
vi.mock('#lib/components/ui/bottom-sheet/index.ts', async () => {
  const actual = await vi.importActual<typeof import('#lib/components/ui/bottom-sheet/index.ts')>(
    '#lib/components/ui/bottom-sheet/index.ts'
  );
  const realRoot = actual.Root as unknown as (
    renderer: unknown,
    props: CapturedBottomSheet & { children?: unknown }
  ) => void;
  return {
    ...actual,
    Root: (renderer: unknown, props: CapturedBottomSheet & { children?: unknown }) => {
      capturedSheets.push({
        open: props.open,
        nested: props.nested,
        class: props.class,
        title: props.title,
        onCloseAutoFocus: props.onCloseAutoFocus
      });
      // Render children directly so SSR tests can inspect the sheet body without portal gating.
      if (props.open && typeof props.children === 'function') {
        (props.children as (r: unknown) => void)(renderer);
        return;
      }
      return realRoot(renderer, props);
    }
  };
});
vi.mock('#lib/components/ui/row-action-menu/index.ts', async () => {
  const actual = await vi.importActual<
    typeof import('#lib/components/ui/row-action-menu/index.ts')
  >('#lib/components/ui/row-action-menu/index.ts');
  const realShell = actual.RowActionMenuShell as unknown as (
    renderer: unknown,
    props: CapturedMenu
  ) => void;
  return {
    ...actual,
    RowActionMenuShell: (renderer: unknown, props: CapturedMenu) => {
      capturedMenus.push({ groups: props.groups });
      return realShell(renderer, props);
    }
  };
});

const { shareSheet, shareSongTarget, shareAlbumTarget, sharePlaylistTarget } =
  await import('#lib/stores/share-sheet.svelte.ts');
const { default: ShareSheet } = await import('./ShareSheet.svelte');
const { default: ShareItemPreviewRow } = await import('./ShareItemPreviewRow.svelte');
const { default: TrackRowMenu } = await import('#lib/components/v2/TrackRowMenu.svelte');

function makeSong(over: Partial<ApiSong> = {}): ApiSong {
  return {
    id: 10,
    fileName: 'nightcall.flac',
    title: 'Nightcall',
    artist: 'Kavinsky',
    album: 'OutRun',
    albumArtist: 'Kavinsky',
    durationSeconds: 258,
    originKind: null,
    hasCoverArt: false,
    isBuilt: true,
    ...over
  } as unknown as ApiSong;
}

beforeEach(() => {
  capturedSheets.length = 0;
  capturedMenus.length = 0;
  shareSheet.reset();
  mockDownloads.available = false;
  mockDownloads.stateOf.mockReset().mockReturnValue(null);
  mockPage.data.user = {
    id: 'owner-1',
    email: 'owner@example.com',
    role: 'Admin',
    isAdmin: true,
    capabilities: ['ManageOwnShares']
  };
});

describe('share-sheet store target builders', () => {
  it('builds an album target with all track ids for findShareLink lookup', () => {
    const songs = [makeSong({ id: 1 }), makeSong({ id: 2 }), makeSong({ id: 3 })];
    const target = shareAlbumTarget({ title: 'OutRun', artist: 'Kavinsky', songs });

    expect(target).toMatchObject({
      scope: 'album',
      songId: 1,
      lookupSongIds: [1, 2, 3],
      title: 'OutRun',
      subtitle: 'Kavinsky',
      album: { title: 'OutRun', artist: 'Kavinsky' }
    });

    expect(shareAlbumTarget({ title: 'Empty', artist: 'Kavinsky', songs: [] })).toBeNull();
  });

  it('builds a playlist target with playlistId and returns null for empty playlists', () => {
    const songs = [makeSong({ id: 1 }), makeSong({ id: 2, hasCoverArt: true })];
    const target = sharePlaylistTarget({
      id: 42,
      name: 'Road Trip',
      songs,
      subtitle: '2 songs'
    });

    expect(target).toMatchObject({
      scope: 'playlist',
      playlistId: 42,
      lookupSongIds: [42],
      title: 'Road Trip',
      subtitle: '2 songs',
      album: null
    });

    expect(sharePlaylistTarget({ id: 42, name: 'Empty', songs: [] })).toBeNull();
  });
});

describe('ShareSheet scoped rendering', () => {
  it('shows song scope for public link and chat, and names the full album for library access', () => {
    shareSheet.show(shareSongTarget(makeSong({ id: 10, title: 'Nightcall', album: 'OutRun' })));

    const { body } = render(ShareSheet);

    expect(body).toContain('Public link (this song)');
    expect(body).toContain('Send in chat (this song)');
    expect(body).toContain('Grant access to OutRun');
    expect(body).toContain('Anyone with the URL can stream and read lyrics');
    expect(body).toContain('Invited friends · full album in their library');
  });

  it('shows album scope for public link and chat when sharing an album', () => {
    shareSheet.show(
      shareAlbumTarget({
        title: 'OutRun',
        artist: 'Kavinsky',
        songs: [makeSong({ id: 10 }), makeSong({ id: 11 })]
      })!
    );

    const { body } = render(ShareSheet);

    expect(body).toContain('Public link (full album)');
    expect(body).toContain('Send in chat (full album)');
    expect(body).toContain('Grant access to OutRun');
  });

  it('shows live playlist public link with expiration options and hides chat and library grants', () => {
    shareSheet.show(
      sharePlaylistTarget({
        id: 42,
        name: 'Road Trip',
        songs: [makeSong({ id: 10 }), makeSong({ id: 11 })],
        subtitle: '2 songs'
      })!
    );

    const { body } = render(ShareSheet);

    expect(body).toContain('Playlist · 2 songs');
    expect(body).toContain('Public link (live playlist)');
    expect(body).toContain('Link expires');
    expect(body).toContain('Never');
    expect(body).toContain('7 days');
    expect(body).not.toContain('Send in chat');
    expect(body).not.toContain('Grant access to');
  });

  it('hides library access when ManageOwnShares is absent or when the song has no album', () => {
    mockPage.data.user = {
      id: 'member-1',
      email: 'member@example.com',
      role: 'Member',
      isAdmin: false,
      capabilities: []
    };
    shareSheet.show(shareSongTarget(makeSong({ id: 10, album: 'OutRun' })));
    const withoutCap = render(ShareSheet);
    expect(withoutCap.body).toContain('Public link (this song)');
    expect(withoutCap.body).not.toContain('Grant access to');

    mockPage.data.user = {
      id: 'owner-1',
      email: 'owner@example.com',
      role: 'Admin',
      isAdmin: true,
      capabilities: ['ManageOwnShares']
    };
    shareSheet.show(shareSongTarget(makeSong({ id: 10, album: null })));
    const withoutAlbum = render(ShareSheet);
    expect(withoutAlbum.body).toContain('Public link (this song)');
    expect(withoutAlbum.body).not.toContain('Grant access to');
  });
});

describe('TrackRowMenu, NowPlayingMoreMenu, and AlbumPage share entry points', () => {
  it('shows one Share… item for owners and zero share items for non-owners in TrackRowMenu', () => {
    const ownerRender = render(TrackRowMenu, {
      props: {
        song: makeSong({ id: 10 }),
        onplay: vi.fn()
      }
    });
    expect(ownerRender.body).toContain('More for Nightcall');
    const ownerLabels = capturedMenus[0].groups.flat().map((a) => a.label);
    expect(ownerLabels.filter((l) => l.toLowerCase().includes('share'))).toEqual(['Share…']);

    capturedMenus.length = 0;
    mockPage.data.user = {
      id: 'friend-1',
      email: 'friend@example.com',
      role: 'Member',
      isAdmin: false,
      capabilities: []
    };
    const friendRender = render(TrackRowMenu, {
      props: {
        song: makeSong({ id: 10 }),
        onplay: vi.fn()
      }
    });
    expect(friendRender.body).toContain('More for Nightcall');
    const friendLabels = capturedMenus[0].groups.flat().map((a) => a.label);
    expect(friendLabels.filter((l) => l.toLowerCase().includes('share'))).toEqual([]);
  });

  it('renders at most 3 groups and no more than 12 items on a playlist row with a failed download', () => {
    mockDownloads.available = true;
    mockDownloads.stateOf.mockReturnValue('failed');

    const { body } = render(TrackRowMenu, {
      props: {
        song: makeSong({ id: 10, originKind: null }),
        onplay: vi.fn(),
        onremove: vi.fn()
      }
    });
    expect(body).toContain('More for Nightcall');

    const groups = capturedMenus[0].groups;
    expect(groups.length).toBeLessThanOrEqual(3);
    expect(groups.flat().length).toBeLessThanOrEqual(12);
    expect(groups.flat().map((a) => a.label)).toContain('Try download again');
    expect(groups.flat().map((a) => a.label)).toContain('Remove from playlist');
  });
});

describe('ShareItemPreviewRow', () => {
  it('renders song scope with cover art and formatted sublabel', () => {
    const { body } = render(ShareItemPreviewRow, {
      props: {
        item: {
          scope: 'song',
          title: 'Nightcall',
          subtitle: 'Kavinsky',
          coverUrl: '/api/songs/10/cover'
        }
      }
    });

    expect(body).toContain('Nightcall');
    expect(body).toContain('Song · Kavinsky');
    expect(body).toContain('mh-cover');
    expect(body).toContain('width: 44px; height: 44px; border-radius: 6px;');
    expect(body).not.toContain('lucide-music');
    expect(body).not.toContain('lucide-disc-3');
  });

  it('renders album scope with cover art and formatted sublabel', () => {
    const { body } = render(ShareItemPreviewRow, {
      props: {
        item: {
          scope: 'album',
          title: 'OutRun',
          subtitle: 'Kavinsky',
          coverUrl: '/api/songs/10/cover'
        }
      }
    });

    expect(body).toContain('OutRun');
    expect(body).toContain('Album · Kavinsky');
    expect(body).toContain('mh-cover');
    expect(body).toContain('width: 44px; height: 44px; border-radius: 6px;');
    expect(body).not.toContain('lucide-music');
    expect(body).not.toContain('lucide-disc-3');
  });

  it('renders Music fallback icon with aria-hidden when song cover art is missing', () => {
    const { body } = render(ShareItemPreviewRow, {
      props: {
        item: {
          scope: 'song',
          title: 'Nightcall',
          subtitle: 'Kavinsky',
          coverUrl: null
        }
      }
    });

    expect(body).toContain('Nightcall');
    expect(body).toContain('Song · Kavinsky');
    expect(body).not.toContain('mh-cover');
    expect(body).toContain('lucide-music');
    expect(body).not.toContain('lucide-disc-3');
    expect(body).toContain('aria-hidden="true"');
  });

  it('renders Disc3 fallback icon with aria-hidden when album cover art is missing', () => {
    const { body } = render(ShareItemPreviewRow, {
      props: {
        item: {
          scope: 'album',
          title: 'OutRun',
          subtitle: 'Kavinsky',
          coverUrl: null
        }
      }
    });

    expect(body).toContain('OutRun');
    expect(body).toContain('Album · Kavinsky');
    expect(body).not.toContain('mh-cover');
    expect(body).toContain('lucide-disc-3');
    expect(body).not.toContain('lucide-music');
    expect(body).toContain('aria-hidden="true"');
  });

  it('renders ListMusic fallback icon with aria-hidden when playlist cover art is missing', () => {
    const { body } = render(ShareItemPreviewRow, {
      props: {
        item: {
          scope: 'playlist',
          title: 'Road Trip',
          subtitle: '2 songs',
          coverUrl: null
        }
      }
    });

    expect(body).toContain('Road Trip');
    expect(body).toContain('Playlist · 2 songs');
    expect(body).not.toContain('mh-cover');
    expect(body).toContain('lucide-list-music');
    expect(body).not.toContain('lucide-disc-3');
    expect(body).not.toContain('lucide-music');
    expect(body).toContain('aria-hidden="true"');
  });

  it('omits trailing separator when subtitle is null, undefined, or empty', () => {
    for (const subtitle of [null, undefined, '']) {
      const songRender = render(ShareItemPreviewRow, {
        props: {
          item: {
            scope: 'song',
            title: 'Untitled',
            subtitle,
            coverUrl: null
          }
        }
      });
      expect(songRender.body).toContain('>Song<');
      expect(songRender.body).not.toContain('Song ·');

      const albumRender = render(ShareItemPreviewRow, {
        props: {
          item: {
            scope: 'album',
            title: 'Untitled Album',
            subtitle,
            coverUrl: null
          }
        }
      });
      expect(albumRender.body).toContain('>Album<');
      expect(albumRender.body).not.toContain('Album ·');
    }
  });
});
