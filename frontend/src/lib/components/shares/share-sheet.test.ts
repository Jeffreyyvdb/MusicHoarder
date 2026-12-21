import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong } from '#lib/api-client.ts';
import type { RowAction } from '#lib/components/ui/row-action-menu/index.ts';

const SRC = join(import.meta.dirname, '..', '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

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

const { shareSheet, shareSongTarget, shareAlbumTarget } =
  await import('#lib/stores/share-sheet.svelte.ts');
const { default: ShareSheet } = await import('./ShareSheet.svelte');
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
  it('builds a song target with song scope and optional album info', () => {
    const song = makeSong({ id: 7, title: 'Nightcall', album: 'OutRun', artist: 'Kavinsky' });
    const target = shareSongTarget(song, { nested: true });

    expect(target).toMatchObject({
      scope: 'song',
      songId: 7,
      lookupSongIds: [7],
      title: 'Nightcall',
      subtitle: 'Kavinsky',
      album: { title: 'OutRun', artist: 'Kavinsky' },
      nested: true
    });

    const single = shareSongTarget(makeSong({ id: 8, album: null }));
    expect(single.album).toBeNull();
  });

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

  it('propagates nested z-index and dark media appearance when opened over Now Playing', () => {
    shareSheet.show(shareSongTarget(makeSong(), { nested: true }));
    const { body } = render(ShareSheet);
    expect(body).toContain('Public link (this song)');

    expect(capturedSheets).toHaveLength(1);
    expect(capturedSheets[0].nested).toBe(true);
    expect(capturedSheets[0].class).toContain('dark');
    expect(typeof capturedSheets[0].onCloseAutoFocus).toBe('function');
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

  it('unifies share menus in NowPlayingMoreMenu and AlbumPage and preserves nested media appearance and focus return', () => {
    const npMenu = readSrc('lib/components/file-browser/now-playing/NowPlayingMoreMenu.svelte');
    expect(npMenu).toContain('Share…');
    expect(npMenu).not.toContain('Share link…');
    expect(npMenu).not.toContain('Send to…');
    expect(npMenu).not.toContain('Share with a friend…');
    expect(npMenu).toContain('nested: true');

    const albumPage = readSrc('lib/components/file-browser/AlbumPage.svelte');
    expect(albumPage).toContain('Share…');
    expect(albumPage).not.toContain('Share link…');
    expect(albumPage).not.toContain('Send to…');
    expect(albumPage).not.toContain('Share with a friend…');

    const shareSheetSrc = readSrc('lib/components/shares/ShareSheet.svelte');
    expect(shareSheetSrc).toContain('findShareLink(');
    expect(shareSheetSrc).not.toContain('createSongShare(');
    expect(shareSheetSrc).toContain('shareLink({ known,');
    expect(shareSheetSrc).toContain('onCloseAutoFocus={makeChildCloseAutoFocus(');

    const sendToSrc = readSrc('lib/components/chat/SendToSheet.svelte');
    expect(sendToSrc).toContain('mediaAppearance()');
    expect(sendToSrc).toContain('onCloseAutoFocus={sendTo.item?.onCloseAutoFocus}');

    const friendDialogSrc = readSrc('lib/components/file-browser/ShareWithFriendDialog.svelte');
    expect(friendDialogSrc).toContain('{onCloseAutoFocus}');

    const infoSrc = readSrc('lib/components/file-browser/now-playing/NowPlayingInfo.svelte');
    expect(infoSrc).toContain('label="View timeline"');
  });
});
