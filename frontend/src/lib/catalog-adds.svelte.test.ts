import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { CatalogTrack } from '#lib/api-client.ts';

const api = vi.hoisted(() => ({
  importTrack: vi.fn(),
  withdrawImportLike: vi.fn(),
  fetchCatalogTrack: vi.fn()
}));
vi.mock('#lib/api-client.ts', () => api);
const toasts = vi.hoisted(() => ({ plain: vi.fn(), success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(toasts.plain, { success: toasts.success, error: toasts.error })
}));

let runs = 0;
const trackWith = (wishlistStatus: string | null = null): CatalogTrack => ({
  deezerId: `t-${(runs += 1)}`,
  title: 'Song',
  artist: 'Artist',
  album: 'Album',
  durationMs: 200_000,
  coverUrl: null,
  explicit: false,
  wishlistStatus
});

let adds: typeof import('#lib/catalog-adds.svelte.ts').catalogAdds;

beforeEach(async () => {
  vi.resetModules();
  for (const call of Object.values(api)) call.mockReset();
  toasts.plain.mockReset();
  toasts.success.mockReset();
  toasts.error.mockReset();
  ({ catalogAdds: adds } = await import('#lib/catalog-adds.svelte.ts'));
});

describe('adding a catalog track', () => {
  it('queues it once and then says so', async () => {
    api.importTrack.mockResolvedValue({
      wishlistItemId: 1,
      jobStarted: true,
      jobId: null,
      status: 'Pending'
    });
    const track = trackWith();
    expect(adds.canAdd(track)).toBe(true);

    await adds.add(track);
    await adds.add(track);

    expect(api.importTrack).toHaveBeenCalledTimes(1);
    expect(api.importTrack).toHaveBeenCalledWith(
      expect.objectContaining({ deezerTrackId: track.deezerId })
    );
    expect(adds.labelOf(track)).toBe('Queued');
    expect(toasts.success).toHaveBeenCalledOnce();
  });

  it('shows what the server already had when the recording was on the wishlist', async () => {
    api.importTrack.mockResolvedValue({
      wishlistItemId: 1,
      jobStarted: false,
      jobId: null,
      status: 'Downloaded'
    });
    const track = trackWith();

    await adds.add(track);

    expect(adds.labelOf(track)).toBe('Downloaded');
    expect(toasts.success).not.toHaveBeenCalled();
    expect(toasts.plain).toHaveBeenCalledOnce();
  });

  it('reads as queued against an older server that sends no status', async () => {
    api.importTrack.mockResolvedValue({ wishlistItemId: 1, jobStarted: true, jobId: null });
    const track = trackWith();

    await adds.add(track);

    expect(adds.labelOf(track)).toBe('Queued');
  });

  it('stays addable after a failed request, and reports it', async () => {
    api.importTrack.mockRejectedValue(new Error('Downloads are disabled.'));
    const track = trackWith();

    await adds.add(track);

    expect(adds.canAdd(track)).toBe(true);
    expect(toasts.error).toHaveBeenCalledWith('Downloads are disabled.');
  });

  it('does not add a track already on the wishlist, but does retry one that failed', async () => {
    api.importTrack.mockResolvedValue({
      wishlistItemId: 1,
      jobStarted: true,
      jobId: null,
      status: 'Pending'
    });

    await adds.add(trackWith('Downloading'));
    expect(api.importTrack).not.toHaveBeenCalled();

    await adds.add(trackWith('NotFound'));
    expect(api.importTrack).toHaveBeenCalledOnce();
  });

  it('lets a track be added again once a newer search shows its download found nothing', async () => {
    api.importTrack.mockResolvedValue({
      wishlistItemId: 1,
      jobStarted: true,
      jobId: null,
      status: 'Pending'
    });
    const track = trackWith();
    await adds.add(track);
    expect(adds.canAdd(track)).toBe(false);

    const later = { ...track, wishlistStatus: 'NotFound' };
    adds.remember([later]);

    expect(adds.canAdd(later)).toBe(true);
  });

  it('keeps a track known after a later search that does not list it', () => {
    const first = trackWith();
    const second = trackWith();
    adds.remember([first]);
    adds.remember([second]);
    expect(adds.track(first.deezerId)).toBe(first);
    expect(adds.track(second.deezerId)).toBe(second);
  });
});

describe('liking a catalog track the library does not have', () => {
  const queued = { wishlistItemId: 7, jobStarted: true, jobId: null, status: 'Pending' };

  it('asks for the song with the like, and shows it liked at once', async () => {
    api.importTrack.mockResolvedValue(queued);
    const track = trackWith();

    const done = adds.like(track);
    expect(adds.isLiked(track)).toBe(true);
    await done;

    expect(api.importTrack).toHaveBeenCalledWith(
      expect.objectContaining({ deezerTrackId: track.deezerId, like: true })
    );
    expect(adds.isLiked(track)).toBe(true);
    expect(adds.labelOf(track)).toBe('Queued');
  });

  it('is not liked after a refusal', async () => {
    api.importTrack.mockRejectedValue(new Error('Downloads are disabled.'));
    const track = trackWith();

    await adds.like(track);

    expect(adds.isLiked(track)).toBe(false);
    expect(adds.canAdd(track)).toBe(true);
    expect(toasts.error).toHaveBeenCalledWith('Downloads are disabled.');
  });

  it('takes the like back from the request it made, and names a song that has arrived', async () => {
    api.importTrack.mockResolvedValue(queued);
    api.withdrawImportLike.mockResolvedValue({ songId: 42 });
    const track = trackWith();
    await adds.like(track);

    const unlikeSong = vi.fn(async () => {});
    await adds.withdrawLike(track, unlikeSong);

    expect(unlikeSong).toHaveBeenCalledExactlyOnceWith(42);

    expect(api.withdrawImportLike).toHaveBeenCalledWith(7);
    expect(adds.isLiked(track)).toBe(false);
  });

  it('stays liked when taking it back failed', async () => {
    api.withdrawImportLike.mockRejectedValue(new Error('offline'));
    const track = { ...trackWith('Pending'), wishlistItemId: 9, likeWaiting: true };
    adds.remember([track]);

    await expect(adds.withdrawLike(track, vi.fn())).rejects.toThrow('offline');

    expect(adds.isLiked(track)).toBe(true);
  });

  it('stays liked when the song had arrived and could not be unliked', async () => {
    api.withdrawImportLike.mockResolvedValue({ songId: 42 });
    const track = { ...trackWith('Pending'), wishlistItemId: 9, likeWaiting: true };
    adds.remember([track]);
    const unlikeSong = vi.fn().mockRejectedValue(new Error('offline'));

    await expect(adds.withdrawLike(track, unlikeSong)).rejects.toThrow('offline');

    expect(adds.isLiked(track)).toBe(true);
  });

  it('is taken back from the request there is now, not one replaced elsewhere', async () => {
    api.importTrack.mockResolvedValue({ wishlistItemId: 7, status: 'Pending' });
    api.withdrawImportLike.mockResolvedValue({ songId: null });
    const track = trackWith();
    await adds.like(track);
    adds.remember([{ ...track, wishlistStatus: 'Pending', wishlistItemId: 8, likeWaiting: true }]);

    await adds.withdrawLike(track, vi.fn());

    expect(api.withdrawImportLike).toHaveBeenCalledExactlyOnceWith(8);
  });

  it('is not taken off the arrived song once somebody else is signed in', async () => {
    let withdrawn!: (result: object) => void;
    api.withdrawImportLike.mockImplementationOnce(
      () => new Promise((resolve) => (withdrawn = resolve))
    );
    const track = { ...trackWith('Pending'), wishlistItemId: 9, likeWaiting: true };
    adds.remember([track]);
    const unlikeSong = vi.fn(async () => {});
    const withdrawal = adds.withdrawLike(track, unlikeSong);

    adds.reset();
    withdrawn({ songId: 42 });
    await withdrawal;

    expect(unlikeSong).not.toHaveBeenCalled();
  });

  it('still counts as asked for after its state was read again while it is on its way', async () => {
    api.importTrack.mockResolvedValue({ wishlistItemId: 7, status: 'Pending' });
    const track = trackWith();
    await adds.like(track);

    adds.remember([{ ...track, wishlistStatus: 'Downloading' }]);
    expect(adds.hasAsked()).toBe(true);
    adds.remember([{ ...track, wishlistStatus: 'Downloaded' }]);
    expect(adds.hasAsked()).toBe(false);
  });

  it('answers that arrive after sign-out leave nothing behind for the next account', async () => {
    let read!: (track: CatalogTrack) => void;
    let queued!: (result: object) => void;
    api.fetchCatalogTrack.mockImplementationOnce(() => new Promise((resolve) => (read = resolve)));
    api.importTrack.mockImplementationOnce(() => new Promise((resolve) => (queued = resolve)));
    const seen = { ...trackWith('Pending'), wishlistItemId: 9, likeWaiting: true };
    const asked = trackWith();
    adds.know(seen.deezerId);
    const like = adds.like(asked);

    adds.reset();
    read(seen);
    queued({ wishlistItemId: 7, status: 'Pending' });
    await like;

    expect(adds.track(seen.deezerId)).toBeUndefined();
    expect(adds.isLiked(asked)).toBe(false);
    expect(adds.hasAsked()).toBe(false);
    api.fetchCatalogTrack.mockResolvedValue({ ...seen, likeWaiting: false });
    adds.know(seen.deezerId);
    await vi.waitFor(() => expect(adds.track(seen.deezerId)?.likeWaiting).toBe(false));
  });

  it('is no longer liked when the request was removed meanwhile', async () => {
    const { ApiError } = await import('#lib/api/core.ts');
    api.withdrawImportLike.mockRejectedValue(new ApiError('That request is gone.', null, 404));
    const track = { ...trackWith('Pending'), wishlistItemId: 9, likeWaiting: true };
    adds.remember([track]);

    await adds.withdrawLike(track, vi.fn());

    expect(adds.isLiked(track)).toBe(false);
  });

  it('reads a track a restored queue knows only by id, once', async () => {
    const track = { ...trackWith('Pending'), likeWaiting: true };
    api.fetchCatalogTrack.mockResolvedValue(track);

    adds.know(track.deezerId);
    adds.know(track.deezerId);
    await vi.waitFor(() => expect(adds.track(track.deezerId)).toEqual(track));

    expect(api.fetchCatalogTrack).toHaveBeenCalledOnce();
    expect(adds.isLiked(track)).toBe(true);
  });
});
