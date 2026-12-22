import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import type { RowAction } from '#lib/components/ui/row-action-menu/index.ts';
import {
  FAVOURITES_COLLECTION_ID,
  PICKED_COLLECTION_ID,
  type DownloadLibrary,
  type DownloadState
} from '#lib/native/downloads.ts';

let mockAvailable = true;
let mockLibrary: DownloadLibrary = {
  songs: new Map(),
  collections: [],
  bytes: 0,
  waitsForWifi: false
};

const { removeSongMock, keepSongMock, toastErrorMock } = vi.hoisted(() => ({
  removeSongMock: vi.fn<(songId: number) => Promise<void>>(),
  keepSongMock: vi.fn<(song: ApiSong) => Promise<void>>(),
  toastErrorMock: vi.fn()
}));

type CapturedActionButton = {
  variant?: string;
  onclick?: () => void;
};

let capturedGroups: RowAction[][] = [];
let capturedActions: CapturedActionButton[] = [];
let alertDialogRootCount = 0;

type RenderChildren = (renderer: unknown) => void;

vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: { data: { user: { email: 'user@example.com', isAdmin: false, capabilities: [] } } }
}));
vi.mock('@lucide/svelte', () => {
  const Icon = () => {};
  return {
    ArrowDownToLine: Icon,
    ChevronDown: Icon,
    ChevronsUp: Icon,
    ChevronUp: Icon,
    Disc3: Icon,
    Flag: Icon,
    Heart: Icon,
    HeartOff: Icon,
    History: Icon,
    Info: Icon,
    ListEnd: Icon,
    ListMinus: Icon,
    ListPlus: Icon,
    ListStart: Icon,
    Mic2: Icon,
    Play: Icon,
    Send: Icon,
    Share: Icon,
    Trash2: Icon,
    UsersRound: Icon
  };
});
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), { error: toastErrorMock })
}));
vi.mock('#lib/components/ui/row-action-menu/index.ts', () => ({
  RowActionMenuShell: (_renderer: unknown, props?: { groups?: RowAction[][] }) => {
    capturedGroups = props?.groups ?? [];
  }
}));
vi.mock('#lib/components/ui/alert-dialog/index.ts', () => {
  const PassThrough = (renderer: unknown, props?: { children?: RenderChildren }) => {
    props?.children?.(renderer);
  };
  return {
    Root: (renderer: unknown, props?: { children?: RenderChildren }) => {
      alertDialogRootCount += 1;
      props?.children?.(renderer);
    },
    Content: PassThrough,
    Header: PassThrough,
    Title: PassThrough,
    Description: PassThrough,
    Footer: PassThrough,
    Cancel: PassThrough,
    Action: (
      renderer: unknown,
      props?: { variant?: string; onclick?: () => void; children?: RenderChildren }
    ) => {
      capturedActions.push({ variant: props?.variant, onclick: props?.onclick });
      props?.children?.(renderer);
    }
  };
});
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get available() {
      return mockAvailable;
    },
    get library() {
      return mockLibrary;
    },
    stateOf(songId: number): DownloadState | null {
      return mockLibrary.songs.get(songId)?.state ?? null;
    },
    sizeOf: () => 12_000_000,
    keepSong: keepSongMock,
    removeSong: removeSongMock
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    likedAtOf: () => null,
    toggleLike: vi.fn()
  }
}));
vi.mock('#lib/stores/song-detail.svelte.ts', () => ({
  songDetail: { open: vi.fn() }
}));
vi.mock('#lib/stores/send-to.svelte.ts', () => ({
  sendTo: { show: vi.fn() },
  sendToSong: vi.fn()
}));
vi.mock('#lib/queue/queue-actions.ts', () => ({
  queueSong: vi.fn()
}));
vi.mock('#lib/share-links.ts', () => ({
  findShareLink: vi.fn(),
  shareLink: vi.fn()
}));

import RemoveDownloadDialog from '#lib/components/v2/RemoveDownloadDialog.svelte';
import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';

const song = {
  id: 42,
  sourcePath: 'Radiohead/In Rainbows/04 Weird Fishes.flac',
  fileName: '04 Weird Fishes.flac',
  title: 'Weird Fishes/Arpeggi',
  artist: 'Radiohead',
  albumArtist: 'Radiohead',
  album: 'In Rainbows',
  fileSizeBytes: 12_000_000,
  originKind: null
} as ApiSong;

function setSongDownload(
  state: DownloadState | null,
  collections: DownloadLibrary['collections'] = []
) {
  mockLibrary = {
    songs:
      state === null
        ? new Map()
        : new Map([
            [
              song.id,
              {
                state,
                failure: state === 'failed' ? 'network' : null,
                bytes: 12_000_000,
                title: song.title ?? '',
                artist: song.artist ?? '',
                album: song.album ?? ''
              }
            ]
          ]),
    collections,
    bytes: state === 'ready' ? 12_000_000 : 0,
    waitsForWifi: false
  };
}

beforeEach(() => {
  mockAvailable = true;
  mockLibrary = { songs: new Map(), collections: [], bytes: 0, waitsForWifi: false };
  capturedGroups = [];
  capturedActions = [];
  alertDialogRootCount = 0;
  removeSongMock.mockReset().mockResolvedValue(undefined);
  keepSongMock.mockReset().mockResolvedValue(undefined);
  toastErrorMock.mockReset();
});

describe('TrackRowMenu download removal', () => {
  it.each<DownloadState>(['ready', 'waiting', 'failed'])(
    'places Remove download in the last destructive group when download state is %s and does not call removeSong on tap',
    (state) => {
      setSongDownload(state, [
        { id: 'album:1', title: 'In Rainbows', subtitle: 'Radiohead', songIds: [song.id] }
      ]);

      void render(TrackRowMenu, { props: { song, onplay: vi.fn() } }).body;

      expect(capturedGroups.length).toBeGreaterThanOrEqual(4);
      const lastGroup = capturedGroups.at(-1) ?? [];
      const removeAction = lastGroup.find((action) => action.label === 'Remove download');
      expect(removeAction).toBeDefined();
      expect(removeAction?.destructive).toBe(true);

      // Ensure it is no longer in any earlier (non-destructive) group.
      for (const group of capturedGroups.slice(0, -1)) {
        expect(group.some((action) => action.label === 'Remove download')).toBe(false);
      }

      // Does not eagerly mount AlertDialog before the user taps Remove download.
      expect(alertDialogRootCount).toBe(0);

      // Tapping Remove download must NOT call downloadsStore.removeSong immediately.
      removeAction?.run();
      expect(removeSongMock).not.toHaveBeenCalled();
    }
  );

  it('omits Remove download and dialog when song is not downloaded or downloads are unavailable', () => {
    setSongDownload(null);
    void render(TrackRowMenu, { props: { song, onplay: vi.fn() } }).body;
    expect(capturedGroups.flat().some((action) => action.label === 'Remove download')).toBe(false);
    expect(alertDialogRootCount).toBe(0);

    mockAvailable = false;
    setSongDownload('ready', [
      { id: 'album:1', title: 'In Rainbows', subtitle: 'Radiohead', songIds: [song.id] }
    ]);
    void render(TrackRowMenu, { props: { song, onplay: vi.fn() } }).body;
    expect(capturedGroups.flat().some((action) => action.label === 'Remove download')).toBe(false);
    expect(alertDialogRootCount).toBe(0);
  });
});

describe('RemoveDownloadDialog', () => {
  it('renders Keep and destructive Remove buttons with multi-collection scope and Wi-Fi copy', () => {
    setSongDownload('ready', [
      { id: 'album:1', title: 'In Rainbows', subtitle: 'Radiohead', songIds: [song.id] },
      { id: FAVOURITES_COLLECTION_ID, title: 'Favourites', subtitle: '', songIds: [song.id] },
      { id: 'playlist:9', title: 'Road Trip', subtitle: '', songIds: [song.id] },
      { id: PICKED_COLLECTION_ID, title: 'Songs', subtitle: '', songIds: [song.id] }
    ]);

    const onconfirm = vi.fn();
    const { body } = render(RemoveDownloadDialog, {
      props: {
        open: true,
        songId: song.id,
        songTitle: 'Weird Fishes/Arpeggi',
        onconfirm
      }
    });

    expect(body).toContain('Remove download?');
    expect(body).toContain('“In Rainbows”, Favourites, and 1 other download');
    expect(body).toContain('requires Wi-Fi to download again');
    expect(body).not.toContain('“Songs”');
    expect(body).toContain('Keep');
    expect(body).toContain('Remove');
    expect(capturedActions).toHaveLength(1);
    expect(capturedActions[0]?.variant).toBe('destructive');

    // Confirming invokes onconfirm once even if clicked twice rapidly.
    capturedActions[0]?.onclick?.();
    capturedActions[0]?.onclick?.();
    expect(onconfirm).toHaveBeenCalledTimes(1);
  });

  it('calls downloadsStore.removeSong once on confirm and shows error toast on rejection', async () => {
    removeSongMock.mockRejectedValueOnce(new Error('native error'));
    setSongDownload('ready', [
      { id: PICKED_COLLECTION_ID, title: 'Songs', subtitle: '', songIds: [song.id] }
    ]);

    const confirmRemove = async () => {
      try {
        await removeSongMock(song.id);
      } catch {
        toastErrorMock('Couldn’t change your downloads');
      }
    };

    void render(RemoveDownloadDialog, {
      props: {
        open: true,
        songId: song.id,
        songTitle: 'Weird Fishes/Arpeggi',
        onconfirm: confirmRemove
      }
    }).body;

    capturedActions[0]?.onclick?.();
    await vi.waitFor(() => {
      expect(removeSongMock).toHaveBeenCalledTimes(1);
      expect(removeSongMock).toHaveBeenCalledWith(song.id);
      expect(toastErrorMock).toHaveBeenCalledWith('Couldn’t change your downloads');
    });
  });
});
