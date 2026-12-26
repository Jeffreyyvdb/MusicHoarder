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

type CapturedMenu = {
  groups: RowAction[][];
};

const capturedMenus: CapturedMenu[] = [];

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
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
    props: { open?: boolean; trailing?: unknown; children?: unknown }
  ) => void;
  return {
    ...actual,
    Root: (
      renderer: unknown,
      props: { open?: boolean; trailing?: unknown; children?: unknown }
    ) => {
      // Render trailing + children directly so SSR tests can inspect header actions and sheet body.
      if (props.open) {
        if (typeof props.trailing === 'function') {
          (props.trailing as (r: unknown) => void)(renderer);
        }
        if (typeof props.children === 'function') {
          (props.children as (r: unknown) => void)(renderer);
        }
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
const {
  ACTIVE_LINK_EXPIRY_WARNING,
  EXPIRY_UPDATE_ERROR_MESSAGE,
  createShareExpirationController,
  formatExpiryDate,
  getExpiryStatus,
  getPublicLinkFooter,
  getPublicLinkSublabel,
  getSheetActionLabel
} = await import('./share-expiration.ts');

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

  it('renders Link expires above Public link across song, album, and playlist scopes', () => {
    const cases = [
      {
        target: shareSongTarget(makeSong({ id: 10, title: 'Nightcall', album: 'OutRun' })),
        actionLabel: 'Public link (this song)'
      },
      {
        target: shareAlbumTarget({
          title: 'OutRun',
          artist: 'Kavinsky',
          songs: [makeSong({ id: 10 }), makeSong({ id: 11 })]
        })!,
        actionLabel: 'Public link (full album)'
      },
      {
        target: sharePlaylistTarget({
          id: 42,
          name: 'Road Trip',
          songs: [makeSong({ id: 10 }), makeSong({ id: 11 })],
          subtitle: '2 songs'
        })!,
        actionLabel: 'Public link (live playlist)'
      }
    ];

    for (const { target, actionLabel } of cases) {
      shareSheet.show(target);
      const { body } = render(ShareSheet);
      const expiresIdx = body.indexOf('Link expires');
      const actionIdx = body.indexOf(actionLabel);
      expect(expiresIdx).toBeGreaterThan(-1);
      expect(actionIdx).toBeGreaterThan(expiresIdx);
      expect(body).toContain('Never expires · Anyone with the URL can stream and read lyrics');
      expect(body).toContain('>Close<');
      expect(body).not.toContain(ACTIVE_LINK_EXPIRY_WARNING);
    }
  });

  it('shows Done, active expiry status, and warning footer when an active link exists', () => {
    const expiresAtUtc = '2026-12-26T18:00:00.000Z';
    shareSheet.show(shareSongTarget(makeSong({ id: 10, title: 'Nightcall', album: 'OutRun' })));

    const { body } = render(ShareSheet, {
      props: {
        initialLink: {
          url: 'https://mh.test/share/tok',
          title: 'Nightcall — Kavinsky',
          songId: 10,
          expiresAtUtc
        }
      }
    });

    const formatted = formatExpiryDate(expiresAtUtc);
    expect(body).toContain('>Done<');
    expect(body).not.toContain('>Close<');
    expect(body).toContain(`Expires ${formatted}`);
    expect(body).toContain(`Expires ${formatted} · Anyone with the URL can stream and read lyrics`);
    expect(body).toContain(ACTIVE_LINK_EXPIRY_WARNING);
  });
});

describe('ShareSheet live expiration controller', () => {
  const fixedNow = Date.parse('2026-12-25T12:00:00.000Z');

  it('keeps unshared preset edits local without calling POST /api/shares until Public link is tapped', async () => {
    const findLink = vi.fn().mockResolvedValue(null);
    const updateExpiration = vi.fn();
    const controller = createShareExpirationController({
      findLink,
      updateExpiration,
      now: () => fixedNow
    });
    const target = shareSongTarget(makeSong({ id: 10 }));

    await controller.load(target);
    expect(getSheetActionLabel(controller.snapshot.existingLink !== null)).toBe('Close');
    expect(getPublicLinkSublabel(controller.snapshot)).toBe(
      'Never expires · Anyone with the URL can stream and read lyrics'
    );
    expect(getExpiryStatus(controller.snapshot)).toBeNull();

    await controller.selectPreset('7d');

    expect(updateExpiration).not.toHaveBeenCalled();
    expect(controller.snapshot.selectedPreset).toBe('7d');
    expect(getPublicLinkSublabel(controller.snapshot)).toBe(
      'Expires in 7 days · Anyone with the URL can stream and read lyrics'
    );
    expect(getPublicLinkFooter('song', false)).not.toBe(ACTIVE_LINK_EXPIRY_WARNING);

    const shareOpts = controller.getPublicLinkOptions();
    expect(shareOpts.known).toBeNull();
    expect(shareOpts.expiresAtUtc).toBe(new Date(fixedNow + 7 * 24 * 60 * 60 * 1000).toISOString());
  });

  it.each([
    {
      name: 'song',
      target: () => shareSongTarget(makeSong({ id: 10 })),
      link: { url: 'https://mh.test/share/s1', title: 'Nightcall', songId: 10, expiresAtUtc: null }
    },
    {
      name: 'album',
      target: () =>
        shareAlbumTarget({
          title: 'OutRun',
          artist: 'Kavinsky',
          songs: [makeSong({ id: 10 }), makeSong({ id: 11 })]
        })!,
      link: { url: 'https://mh.test/share/a1', title: 'OutRun', songId: 11, expiresAtUtc: null }
    },
    {
      name: 'playlist',
      target: () =>
        sharePlaylistTarget({
          id: 42,
          name: 'Road Trip',
          songs: [makeSong({ id: 10 })],
          subtitle: '1 song'
        })!,
      link: {
        url: 'https://mh.test/share/p1',
        title: 'Road Trip',
        playlistId: 42,
        expiresAtUtc: null
      }
    }
  ])(
    'immediately saves expiry presets for an active $name link and survives closing via Done',
    async ({ target: buildTarget, link }) => {
      const expectedExpiry = new Date(fixedNow + 24 * 60 * 60 * 1000).toISOString();
      let resolveSave!: (value: import('#lib/share-links.ts').ShareLink) => void;
      const savePromise = new Promise<import('#lib/share-links.ts').ShareLink>((resolve) => {
        resolveSave = resolve;
      });
      const findLink = vi.fn().mockResolvedValue(link);
      const updateExpiration = vi.fn().mockReturnValue(savePromise);
      const controller = createShareExpirationController({
        findLink,
        updateExpiration,
        now: () => fixedNow
      });
      const target = buildTarget();

      await controller.load(target);
      expect(getSheetActionLabel(controller.snapshot.existingLink !== null)).toBe('Done');
      expect(getPublicLinkFooter(target.scope, true)).toBe(ACTIVE_LINK_EXPIRY_WARNING);

      const pending = controller.selectPreset('24h');
      expect(getExpiryStatus(controller.snapshot)).toEqual({ text: 'Saving…', tone: 'muted' });
      expect(updateExpiration).toHaveBeenCalledWith({
        known: link,
        songId: target.songId,
        playlistId: target.playlistId,
        scope: target.scope,
        expiresAtUtc: expectedExpiry
      });

      const savedLink = { ...link, expiresAtUtc: expectedExpiry };
      resolveSave(savedLink);
      await pending;

      expect(getExpiryStatus(controller.snapshot)).toEqual({
        text: `Saved · Expires ${formatExpiryDate(expectedExpiry)}`,
        tone: 'saved'
      });
      expect(getPublicLinkSublabel(controller.snapshot)).toBe(
        'Expires in 24h · Anyone with the URL can stream and read lyrics'
      );

      // Tapping Public link reuses the already-saved known link without re-sending expiration.
      expect(controller.getPublicLinkOptions()).toEqual({ known: savedLink });

      // Closing via Done resets transient sheet state; reopening reads the updated link.
      controller.reset();
      findLink.mockResolvedValueOnce(savedLink);
      await controller.load(target);
      expect(controller.snapshot.existingLink?.expiresAtUtc).toBe(expectedExpiry);
      expect(getExpiryStatus(controller.snapshot)).toEqual({
        text: `Expires ${formatExpiryDate(expectedExpiry)}`,
        tone: 'muted'
      });
    }
  );

  it('shows inline error and reverts displayed selection to last confirmed expiry on failure', async () => {
    const initialExpiry = '2026-12-30T12:00:00.000Z';
    const link = {
      url: 'https://mh.test/share/s1',
      title: 'Nightcall',
      songId: 10,
      expiresAtUtc: initialExpiry
    };
    const findLink = vi.fn().mockResolvedValue(link);
    const updateExpiration = vi.fn().mockRejectedValueOnce(new Error('offline'));
    const controller = createShareExpirationController({
      findLink,
      updateExpiration,
      now: () => fixedNow
    });

    await controller.load(shareSongTarget(makeSong({ id: 10 })));
    expect(controller.snapshot.selectedPreset).toBeUndefined();

    await controller.selectPreset('24h');

    expect(controller.snapshot.selectedPreset).toBeUndefined();
    expect(getExpiryStatus(controller.snapshot)).toEqual({
      text: EXPIRY_UPDATE_ERROR_MESSAGE,
      tone: 'error'
    });
    expect(getPublicLinkSublabel(controller.snapshot)).toBe(
      `Expires ${formatExpiryDate(initialExpiry)} · Anyone with the URL can stream and read lyrics`
    );

    // Retrying succeeds and clears the error.
    updateExpiration.mockResolvedValueOnce({ ...link, expiresAtUtc: null });
    await controller.selectPreset('never');
    expect(updateExpiration).toHaveBeenLastCalledWith({
      known: link,
      songId: 10,
      playlistId: undefined,
      scope: 'song',
      clearExpiration: true
    });
    expect(controller.snapshot.selectedPreset).toBe('never');
    expect(getExpiryStatus(controller.snapshot)).toEqual({
      text: 'Saved · Never expires',
      tone: 'saved'
    });
  });
});

describe('TrackRowMenu share entry', () => {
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

  it.each([
    ['song', 'Nightcall', 'Kavinsky', 'Song · Kavinsky', 'lucide-music'],
    ['album', 'OutRun', 'Kavinsky', 'Album · Kavinsky', 'lucide-disc-3'],
    ['playlist', 'Road Trip', '2 songs', 'Playlist · 2 songs', 'lucide-list-music']
  ] as const)(
    'renders %s fallback icon with aria-hidden when cover art is missing',
    (scope, title, subtitle, label, iconClass) => {
      const { body } = render(ShareItemPreviewRow, {
        props: {
          item: { scope, title, subtitle, coverUrl: null }
        }
      });

      expect(body).toContain(title);
      expect(body).toContain(label);
      expect(body).not.toContain('mh-cover');
      expect(body).toContain(iconClass);
      expect(body).toContain('aria-hidden="true"');
    }
  );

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
