import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ArtistDiscography, FollowedArtist } from '#lib/api-client.ts';

type ToastOptionsArg = {
  description?: string;
  duration?: number;
  action?: { label: string; onClick: () => void };
  onAutoClose?: () => void;
  onDismiss?: () => void;
};

const {
  toastMock,
  toastErrorMock,
  toastSuccessMock,
  toastDismissMock,
  fetchArtistDiscographyMock,
  followArtistMock,
  unfollowArtistMock,
  updateFollowMock
} = vi.hoisted(() => {
  const error = vi.fn();
  const success = vi.fn();
  const dismiss = vi.fn();
  const toast = Object.assign(
    vi.fn((_message: string, _options?: ToastOptionsArg) => 'toast-artist-1'),
    { error, success, dismiss }
  );
  return {
    toastMock: toast,
    toastErrorMock: error,
    toastSuccessMock: success,
    toastDismissMock: dismiss,
    fetchArtistDiscographyMock: vi.fn(),
    followArtistMock: vi.fn(),
    unfollowArtistMock: vi.fn(),
    updateFollowMock: vi.fn()
  };
});

vi.mock('svelte-sonner', () => ({ toast: toastMock }));
vi.mock('#lib/api-client.ts', () => ({
  acquireArtistReleases: vi.fn(),
  chooseArtistCatalog: vi.fn(),
  fetchArtistDiscography: fetchArtistDiscographyMock,
  followArtist: followArtistMock,
  unfollowArtist: unfollowArtistMock,
  updateFollow: updateFollowMock
}));

import { ArtistPageState } from './artist-page.svelte.ts';

const radioheadFollow: FollowedArtist = {
  id: 42,
  name: 'Radiohead',
  deezerArtistId: '399',
  pictureUrl: null,
  releaseKinds: ['album', 'ep'],
  autoDownload: true,
  followedAtUtc: '2026-01-01T00:00:00Z',
  lastCheckedAtUtc: '2026-12-09T10:00:00Z',
  nextCheckAtUtc: '2026-12-10T10:00:00Z',
  lastError: null,
  newReleaseCount: 2
};

const discography: ArtistDiscography = {
  artist: 'Radiohead',
  catalog: {
    status: 'followed',
    deezerArtistId: '399',
    name: 'Radiohead',
    pictureUrl: null,
    fans: 5_000_000
  },
  candidates: [],
  follow: radioheadFollow,
  releases: [],
  releasesUnavailable: false,
  downloadsEnabled: true,
  canChooseCatalogArtist: false
};

function lastToastOptions(): ToastOptionsArg {
  const call = toastMock.mock.calls.at(-1);
  if (!call?.[1]) throw new Error('Expected toast to be called with options');
  return call[1];
}

describe('ArtistPageState deferred unfollow', () => {
  beforeEach(() => {
    toastMock.mockClear();
    toastErrorMock.mockClear();
    toastSuccessMock.mockClear();
    toastDismissMock.mockClear();
    fetchArtistDiscographyMock.mockReset();
    followArtistMock.mockReset();
    unfollowArtistMock.mockReset();
    updateFollowMock.mockReset();
  });

  it('hides the follow optimistically and restores all settings on Undo without calling unfollowArtist', async () => {
    fetchArtistDiscographyMock.mockResolvedValue(discography);
    const state = new ArtistPageState();
    await state.load('Radiohead');

    await state.toggleFollow();

    expect(state.follow).toBeNull();
    expect(unfollowArtistMock).not.toHaveBeenCalled();
    expect(toastMock).toHaveBeenCalledWith(
      'Unfollowed Radiohead',
      expect.objectContaining({
        description: 'Albums and EPs · downloads automatically',
        duration: 10_000
      })
    );

    lastToastOptions().action?.onClick();
    lastToastOptions().onDismiss?.();

    expect(state.follow).toEqual(radioheadFollow);
    expect(state.follow?.releaseKinds).toEqual(['album', 'ep']);
    expect(state.follow?.autoDownload).toBe(true);
    expect(state.follow?.lastCheckedAtUtc).toBe('2026-12-09T10:00:00Z');
    expect(unfollowArtistMock).not.toHaveBeenCalled();
  });

  it('cancels a pending unfollow cleanly when Follow is clicked again within the window', async () => {
    fetchArtistDiscographyMock.mockResolvedValue(discography);
    const state = new ArtistPageState();
    await state.load('Radiohead');

    await state.toggleFollow();
    expect(state.follow).toBeNull();

    await state.toggleFollow();

    expect(toastDismissMock).toHaveBeenCalledWith('toast-artist-1');
    expect(state.follow).toEqual(radioheadFollow);
    expect(followArtistMock).not.toHaveBeenCalled();
    expect(unfollowArtistMock).not.toHaveBeenCalled();
  });

  it('commits unfollowArtist once when the toast auto-closes', async () => {
    fetchArtistDiscographyMock.mockResolvedValue(discography);
    unfollowArtistMock.mockResolvedValue(undefined);
    const state = new ArtistPageState();
    await state.load('Radiohead');

    await state.toggleFollow();
    lastToastOptions().onAutoClose?.();
    lastToastOptions().onDismiss?.();

    await vi.waitFor(() => expect(unfollowArtistMock).toHaveBeenCalledTimes(1));
    expect(unfollowArtistMock).toHaveBeenCalledWith(42);
    expect(state.follow).toBeNull();
    expect(state.data?.follow).toBeNull();
  });

  it('restores the follow and shows an error toast if deferred unfollowArtist fails', async () => {
    fetchArtistDiscographyMock.mockResolvedValue(discography);
    unfollowArtistMock.mockRejectedValue(new Error('Network offline'));
    const state = new ArtistPageState();
    await state.load('Radiohead');

    await state.toggleFollow();
    expect(state.follow).toBeNull();

    lastToastOptions().onDismiss?.();

    await vi.waitFor(() => expect(toastErrorMock).toHaveBeenCalledTimes(1));
    expect(toastErrorMock).toHaveBeenCalledWith("Couldn't unfollow Radiohead", {
      description: 'Network offline'
    });
    expect(state.follow).toEqual(radioheadFollow);
  });
});

describe('ArtistPageState answers that arrive late', () => {
  it('does not put a follow on the artist opened since', async () => {
    const page = new ArtistPageState();
    fetchArtistDiscographyMock.mockResolvedValueOnce({ ...discography, follow: null });
    await page.load('Radiohead');
    let answer!: (follow: FollowedArtist) => void;
    followArtistMock.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
    const following = page.toggleFollow();

    const other = { ...discography, artist: 'Air', follow: null };
    fetchArtistDiscographyMock.mockResolvedValueOnce(other);
    await page.load('Air');
    answer(radioheadFollow);
    await following;

    expect(page.data).toEqual(other);
  });

  it('sends one change of the follow settings at a time', async () => {
    const page = new ArtistPageState();
    fetchArtistDiscographyMock.mockResolvedValueOnce(discography);
    await page.load('Radiohead');
    updateFollowMock.mockReset();
    let answer!: (follow: FollowedArtist) => void;
    updateFollowMock.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));

    const first = page.updateFollow({ releaseKinds: ['album', 'ep', 'single'] });
    expect(page.followSaving).toBe(true);
    await page.updateFollow({ releaseKinds: ['album', 'ep', 'compilation'] });
    expect(updateFollowMock).toHaveBeenCalledOnce();
    answer({ ...radioheadFollow, releaseKinds: ['album', 'ep', 'single'] });
    await first;
    expect(page.follow?.releaseKinds).toEqual(['album', 'ep', 'single']);
    expect(page.followSaving).toBe(false);
  });
});
