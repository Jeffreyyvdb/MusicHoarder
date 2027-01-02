import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { SongShareView } from './api-client';

// The module under test talks to the API client and the toaster; both are stubbed so the tests can
// count what reaches the server.
const api = vi.hoisted(() => ({
  createPlaylistShare: vi.fn(),
  createSongShare: vi.fn(),
  listSongShares: vi.fn(),
  shareUrl: (token: string) => `https://mh.test/share/${token}`
}));
vi.mock('#lib/api-client.ts', () => api);
vi.mock('svelte-sonner', () => ({
  toast: { success: vi.fn(), error: vi.fn(), info: vi.fn(), loading: vi.fn(() => 'pending') }
}));

const {
  findShareLink,
  pickExistingShare,
  resetShareLinkCache,
  shareLink,
  updateShareLinkExpiration
} = await import('./share-links');
const { toast } = await import('svelte-sonner');

function view(over: Partial<SongShareView>): SongShareView {
  return {
    id: 1,
    token: 'tok',
    scope: 'Song',
    songId: 1,
    createdAtUtc: '2026-09-01T00:00:00Z',
    title: 'Nightswim',
    artist: 'Aurora Vale',
    ...over
  };
}

// The links below carry fixed expiry dates, and an expired link is not offered.
beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-12-26T12:00:00.000Z') });
});
afterEach(() => {
  vi.useRealTimers();
});

describe('pickExistingShare', () => {
  it('matches the scope, ignoring links for the other scope', () => {
    const shares = [view({ id: 1, songId: 5, scope: 'Album' }), view({ id: 2, songId: 5 })];
    expect(pickExistingShare(shares, [5], 'song')?.id).toBe(2);
    expect(pickExistingShare(shares, [5], 'album')?.id).toBe(1);
  });

  it('finds an album link created from any of its tracks, preferring earlier ids', () => {
    const shares = [
      view({ id: 1, songId: 9, scope: 'Album' }),
      view({ id: 2, songId: 7, scope: 'Album' })
    ];
    expect(pickExistingShare(shares, [3, 7, 9], 'album')?.id).toBe(2);
    expect(pickExistingShare(shares, [3, 4], 'album')).toBeNull();
  });

  it('matches playlist links by playlistId and ignores expired links', () => {
    const shares = [
      view({ id: 1, songId: null, playlistId: 42, scope: 'Playlist', token: 'pl-active' }),
      view({
        id: 2,
        songId: null,
        playlistId: 99,
        scope: 'Playlist',
        token: 'pl-expired',
        expiresAtUtc: '2020-01-01T00:00:00Z'
      })
    ];
    expect(pickExistingShare(shares, [42], 'playlist')?.id).toBe(1);
    expect(pickExistingShare(shares, [99], 'playlist')).toBeNull();
  });
});

describe('findShareLink', () => {
  beforeEach(() => {
    resetShareLinkCache();
    api.listSongShares.mockReset();
    api.createSongShare.mockReset();
  });

  it('never creates a link — opening a menu must not publish one', async () => {
    api.listSongShares.mockResolvedValue([]);
    expect(await findShareLink([48], 'song')).toBeNull();
    expect(api.createSongShare).not.toHaveBeenCalled();
  });

  it('hands back the existing link as a URL and a title', async () => {
    api.listSongShares.mockResolvedValue([view({ songId: 48, token: 'abc' })]);
    expect(await findShareLink([48], 'song')).toEqual({
      url: 'https://mh.test/share/abc',
      title: 'Nightswim — Aurora Vale',
      songId: 48,
      skin: null
    });
  });

  it('asks the server once for a run of menu opens', async () => {
    api.listSongShares.mockResolvedValue([]);
    await findShareLink([1], 'song');
    await findShareLink([2], 'song');
    await findShareLink([3], 'album');
    expect(api.listSongShares).toHaveBeenCalledTimes(1);
  });

  it('treats a failed lookup as no link rather than an error', async () => {
    api.listSongShares.mockRejectedValue(new Error('403'));
    expect(await findShareLink([1], 'song')).toBeNull();
  });
});

describe('shareLink', () => {
  const share = vi.fn();
  const writeText = vi.fn();

  beforeEach(() => {
    resetShareLinkCache();
    api.createPlaylistShare.mockReset();
    api.createSongShare.mockReset();
    api.listSongShares.mockReset();
    share.mockReset().mockResolvedValue(undefined);
    writeText.mockReset().mockResolvedValue(undefined);
    vi.mocked(toast.loading).mockClear();
    vi.mocked(toast.success).mockClear();
    vi.mocked(toast.info).mockClear();
    vi.mocked(toast.error).mockClear();
    vi.stubGlobal('navigator', { share, canShare: () => true, clipboard: { writeText } });
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('opens the share sheet straight from the tap when the link already exists', () => {
    shareLink({ known: { url: 'u', title: 't' }, songId: 1, scope: 'song' });
    // Synchronously: nothing may be awaited before navigator.share, or iOS refuses the sheet.
    expect(share).toHaveBeenCalledWith({ url: 'u', title: 't' });
    expect(api.createSongShare).not.toHaveBeenCalled();
    // Nothing to wait for, so nothing to announce.
    expect(toast.loading).not.toHaveBeenCalled();
  });

  it('turns the pending toast into the copied one when the clipboard takes the link', async () => {
    const write = vi.fn().mockResolvedValue(undefined);
    vi.stubGlobal(
      'ClipboardItem',
      class {
        constructor(readonly items: Record<string, Promise<Blob>>) {}
      }
    );
    vi.stubGlobal('navigator', { share, canShare: () => true, clipboard: { writeText, write } });
    api.createSongShare.mockResolvedValue(view({ songId: 48, token: 'new', scope: 'Album' }));
    shareLink({ known: null, songId: 48, scope: 'album' });
    // The write is started inside the tap, before the link exists.
    expect(write).toHaveBeenCalledTimes(1);
    await vi.waitFor(() => expect(toast.success).toHaveBeenCalled());
    const [title, opts] = vi.mocked(toast.success).mock.calls[0];
    expect(title).toBe('Share link copied');
    // Same toast, not a second one, and back on the Toaster's default lifetime.
    expect(opts?.id).toBe('pending');
    expect(opts).toHaveProperty('duration', undefined);
    expect(opts?.description).toBe('Anyone with the link can play this album and see its lyrics.');
    expect((opts?.action as { label: string }).label).toBe('Share…');
  });

  it('creates the link only when Share… is picked and nothing exists yet', async () => {
    api.createSongShare.mockResolvedValue(view({ songId: 48, token: 'new' }));
    shareLink({ known: null, songId: 48, scope: 'song' });
    expect(api.createSongShare).toHaveBeenCalledWith(48, 'song', 'default', undefined);
    // No promise-valued ClipboardItem here (as in an older browser): the toast shows the link, and
    // the share sheet is one activated tap away on it.
    await vi.waitFor(() => expect(toast.info).toHaveBeenCalled());
    const [title, opts] = vi.mocked(toast.info).mock.calls[0];
    expect(title).toBe('Share link created');
    expect(opts?.id).toBe('pending');
    expect(opts?.description).toBe('https://mh.test/share/new');
    expect((opts?.action as { label: string }).label).toBe('Share…');
    expect(share).not.toHaveBeenCalled();
  });

  it('syncs the skin on the matched album track token and does not repeat on a second tap', () => {
    api.createSongShare.mockResolvedValue(
      view({ songId: 7, token: 'tok', scope: 'Album', skin: null })
    );
    const known = { url: 'u', title: 't', songId: 7, skin: 'hardware' as string | null };
    // AlbumPage passes track 1 (songId: 3), while the existing album token belongs to track 2 (songId: 7).
    shareLink({ known, songId: 3, scope: 'album' });
    expect(share).toHaveBeenCalledWith({ url: 'u', title: 't' });
    expect(api.createSongShare).toHaveBeenCalledTimes(1);
    expect(api.createSongShare).toHaveBeenCalledWith(7, 'album', 'default', undefined);

    // A second tap on the same known link sees the updated skin and does not re-POST.
    shareLink({ known, songId: 3, scope: 'album' });
    expect(api.createSongShare).toHaveBeenCalledTimes(1);
  });

  it('says so when the expiration of an existing link could not be changed', async () => {
    api.createSongShare.mockRejectedValue(new Error('offline'));
    const known = { url: 'u', title: 't', songId: 7 };
    shareLink({ known, songId: 7, scope: 'song', expiresAtUtc: '2027-01-01T00:00:00.000Z' });
    await vi.waitFor(() =>
      expect(toast.error).toHaveBeenCalledWith(
        'The link still works, but its expiration could not be changed',
        { description: 'Open Share again to retry.' }
      )
    );
  });

  it('says so when the link cannot be created', async () => {
    api.createSongShare.mockRejectedValue(new Error('Song with id 48 not found.'));
    shareLink({ known: null, songId: 48, scope: 'song' });
    await vi.waitFor(() =>
      expect(toast.error).toHaveBeenCalledWith('Song with id 48 not found.', {
        id: 'pending',
        duration: undefined
      })
    );
  });

  it('mints a playlist link with optional expiration via createPlaylistShare', async () => {
    const expiresAtUtc = '2027-01-01T00:00:00.000Z';
    api.createPlaylistShare.mockResolvedValue(
      view({
        id: 5,
        songId: null,
        playlistId: 12,
        scope: 'Playlist',
        token: 'pl-tok',
        title: 'Road Trip',
        artist: null,
        expiresAtUtc
      })
    );
    shareLink({ known: null, playlistId: 12, scope: 'playlist', expiresAtUtc });
    expect(api.createPlaylistShare).toHaveBeenCalledWith(12, 'default', {
      expiresAtUtc,
      clearExpiration: undefined
    });
    await vi.waitFor(() => expect(toast.info).toHaveBeenCalled());
    const [title, opts] = vi.mocked(toast.info).mock.calls[0];
    expect(title).toBe('Share link created');
    expect(opts?.description).toBe('https://mh.test/share/pl-tok');
  });
});

describe('updateShareLinkExpiration', () => {
  beforeEach(() => {
    resetShareLinkCache();
    api.createPlaylistShare.mockReset();
    api.createSongShare.mockReset();
    api.listSongShares.mockReset();
  });

  it('persists a new expiry on an existing song link and updates the cached link', async () => {
    const initial = view({ id: 10, songId: 48, token: 'song-tok', expiresAtUtc: null });
    const expiresAtUtc = '2027-01-02T00:00:00.000Z';
    api.listSongShares.mockResolvedValue([initial]);
    api.createSongShare.mockResolvedValue({ ...initial, expiresAtUtc });

    const known = (await findShareLink([48], 'song'))!;
    const updated = await updateShareLinkExpiration({
      known,
      songId: 48,
      scope: 'song',
      expiresAtUtc
    });

    expect(api.createSongShare).toHaveBeenCalledWith(48, 'song', undefined, { expiresAtUtc });
    expect(updated.expiresAtUtc).toBe(expiresAtUtc);

    // Re-reading from cache reflects the updated expiry without another GET /api/shares.
    const cached = await findShareLink([48], 'song');
    expect(cached?.expiresAtUtc).toBe(expiresAtUtc);
    expect(api.listSongShares).toHaveBeenCalledTimes(1);
  });

  it('clears expiry on an existing album link using the matched track songId', async () => {
    const initial = view({
      id: 11,
      songId: 7,
      scope: 'Album',
      token: 'alb-tok',
      expiresAtUtc: '2027-01-02T00:00:00.000Z'
    });
    api.listSongShares.mockResolvedValue([initial]);
    api.createSongShare.mockResolvedValue({ ...initial, expiresAtUtc: null });

    const known = (await findShareLink([3, 7, 9], 'album'))!;
    const updated = await updateShareLinkExpiration({
      known,
      songId: 3,
      scope: 'album',
      clearExpiration: true
    });

    expect(api.createSongShare).toHaveBeenCalledWith(7, 'album', undefined, {
      clearExpiration: true
    });
    expect(updated.expiresAtUtc).toBeUndefined();

    const cached = await findShareLink([3, 7, 9], 'album');
    expect(cached?.expiresAtUtc).toBeUndefined();
  });

  it('persists expiry on an existing playlist link and preserves cache on failure', async () => {
    const initial = view({
      id: 12,
      songId: null,
      playlistId: 42,
      scope: 'Playlist',
      token: 'pl-tok',
      expiresAtUtc: '2027-01-02T00:00:00.000Z'
    });
    api.listSongShares.mockResolvedValue([initial]);
    const known = (await findShareLink([42], 'playlist'))!;

    api.createPlaylistShare.mockRejectedValueOnce(new Error('network error'));
    await expect(
      updateShareLinkExpiration({
        known,
        playlistId: 42,
        scope: 'playlist',
        expiresAtUtc: '2027-01-09T00:00:00.000Z'
      })
    ).rejects.toThrow('network error');

    // Failed update must leave the cached link at the last confirmed expiry.
    expect((await findShareLink([42], 'playlist'))?.expiresAtUtc).toBe('2027-01-02T00:00:00.000Z');

    const nextExpiry = '2027-01-09T00:00:00.000Z';
    api.createPlaylistShare.mockResolvedValueOnce({ ...initial, expiresAtUtc: nextExpiry });
    const updated = await updateShareLinkExpiration({
      known,
      playlistId: 42,
      scope: 'playlist',
      expiresAtUtc: nextExpiry
    });

    expect(api.createPlaylistShare).toHaveBeenCalledWith(42, undefined, {
      expiresAtUtc: nextExpiry
    });
    expect(updated.expiresAtUtc).toBe(nextExpiry);
    expect((await findShareLink([42], 'playlist'))?.expiresAtUtc).toBe(nextExpiry);
  });
});
