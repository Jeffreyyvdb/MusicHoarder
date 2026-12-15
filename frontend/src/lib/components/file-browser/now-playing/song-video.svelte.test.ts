import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { SongVideoInfo } from '#lib/api-client.ts';

const apiMocks = vi.hoisted(() => ({
  deleteSongVideo: vi.fn<(songId: number) => Promise<void>>(),
  fetchSongVideo: vi.fn<(songId: number, url?: string) => Promise<SongVideoInfo>>(),
  getSongVideoInfo: vi.fn<(songId: number) => Promise<SongVideoInfo | null>>(),
  getSongVideoInfoUntilSettled:
    vi.fn<
      (
        songId: number,
        opts?: { signal?: AbortSignal; onRetry?: () => void }
      ) => Promise<SongVideoInfo | null>
    >(),
  resetSongVideoOffset: vi.fn<(songId: number) => Promise<SongVideoInfo>>(),
  setSongVideoOffset: vi.fn<(songId: number, offsetMs: number) => Promise<SongVideoInfo>>()
}));

vi.mock('#lib/api-client.ts', () => apiMocks);

const { SongVideo } = await import('./song-video.svelte');

function makeInfo(overrides: Partial<SongVideoInfo> = {}): SongVideoInfo {
  return {
    status: 'Ready',
    syncOffsetMs: 0,
    syncSource: 'AutoAligned',
    syncConfidence: 0.9,
    fetchedAtUtc: '2026-01-01T00:00:00Z',
    ...overrides
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (err: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

async function flushMicrotasks() {
  for (let i = 0; i < 4; i++) await Promise.resolve();
}

async function loadedVideo(songId: number, info: SongVideoInfo = makeInfo()) {
  apiMocks.getSongVideoInfoUntilSettled.mockResolvedValueOnce(info);
  const video = new SongVideo();
  const stop = video.load(songId);
  await flushMicrotasks();
  return { video, stop };
}

beforeEach(() => {
  vi.clearAllMocks();
});

describe('SongVideo offset sequencing', () => {
  it('updates offsetMs optimistically and commits the confirmed server response', async () => {
    const { video } = await loadedVideo(1, makeInfo({ syncOffsetMs: 200 }));
    const req = deferred<SongVideoInfo>();
    apiMocks.setSongVideoOffset.mockReturnValueOnce(req.promise);

    const pending = video.nudge(100);
    expect(video.offsetMs).toBe(300);
    expect(apiMocks.setSongVideoOffset).toHaveBeenCalledWith(1, 300);

    const updated = makeInfo({ syncOffsetMs: 300, syncSource: 'Manual' });
    req.resolve(updated);

    await expect(pending).resolves.toBe(true);
    expect(video.offsetMs).toBe(300);
    expect(video.info).toEqual(updated);
  });

  it('keeps the second nudge response when two overlapping nudges resolve out of order', async () => {
    const { video } = await loadedVideo(1, makeInfo({ syncOffsetMs: 0 }));
    const first = deferred<SongVideoInfo>();
    const second = deferred<SongVideoInfo>();
    apiMocks.setSongVideoOffset
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);

    const firstCall = video.nudge(100);
    expect(video.offsetMs).toBe(100);

    const secondCall = video.nudge(100);
    expect(video.offsetMs).toBe(200);
    expect(apiMocks.setSongVideoOffset).toHaveBeenNthCalledWith(1, 1, 100);
    expect(apiMocks.setSongVideoOffset).toHaveBeenNthCalledWith(2, 1, 200);

    const secondInfo = makeInfo({ syncOffsetMs: 200, syncSource: 'Manual' });
    second.resolve(secondInfo);
    await expect(secondCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(200);
    expect(video.info).toEqual(secondInfo);

    // Older first response arrives later and must be ignored.
    const staleFirstInfo = makeInfo({ syncOffsetMs: 100, syncSource: 'Manual' });
    first.resolve(staleFirstInfo);
    await expect(firstCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(200);
    expect(video.info).toEqual(secondInfo);
  });

  it('ignores a stale nudge rejection after a newer nudge has been issued', async () => {
    const { video } = await loadedVideo(1, makeInfo({ syncOffsetMs: 0 }));
    const first = deferred<SongVideoInfo>();
    const second = deferred<SongVideoInfo>();
    apiMocks.setSongVideoOffset
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);

    const firstCall = video.nudge(100);
    const secondCall = video.nudge(100);

    first.reject(new Error('network blip'));
    await expect(firstCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(200);

    const secondInfo = makeInfo({ syncOffsetMs: 200, syncSource: 'Manual' });
    second.resolve(secondInfo);
    await expect(secondCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(200);
    expect(video.info).toEqual(secondInfo);
  });

  it('reverts offsetMs to the last confirmed value and returns false when the latest nudge rejects', async () => {
    const initial = makeInfo({ syncOffsetMs: 400, syncSource: 'Manual' });
    const { video } = await loadedVideo(1, initial);
    apiMocks.setSongVideoOffset.mockRejectedValueOnce(new Error('server error'));

    await expect(video.nudge(-100)).resolves.toBe(false);
    expect(video.offsetMs).toBe(400);
    expect(video.info).toEqual(initial);
  });

  it('ignores a stale in-flight nudge when resetAuto is called after it', async () => {
    const { video } = await loadedVideo(1, makeInfo({ syncOffsetMs: 500, syncSource: 'Manual' }));
    const nudgeReq = deferred<SongVideoInfo>();
    const resetReq = deferred<SongVideoInfo>();
    apiMocks.setSongVideoOffset.mockReturnValueOnce(nudgeReq.promise);
    apiMocks.resetSongVideoOffset.mockReturnValueOnce(resetReq.promise);

    const nudgeCall = video.nudge(100);
    expect(video.offsetMs).toBe(600);

    const resetCall = video.resetAuto();

    const resetInfo = makeInfo({ syncOffsetMs: -250, syncSource: 'AutoAligned' });
    resetReq.resolve(resetInfo);
    await expect(resetCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(-250);
    expect(video.info).toEqual(resetInfo);

    // Late nudge response must not overwrite the resetAuto result.
    nudgeReq.resolve(makeInfo({ syncOffsetMs: 600, syncSource: 'Manual' }));
    await expect(nudgeCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(-250);
    expect(video.info).toEqual(resetInfo);
  });

  it('ignores a stale resetAuto response when a newer nudge is issued', async () => {
    const { video } = await loadedVideo(1, makeInfo({ syncOffsetMs: 500, syncSource: 'Manual' }));
    const resetReq = deferred<SongVideoInfo>();
    const nudgeReq = deferred<SongVideoInfo>();
    apiMocks.resetSongVideoOffset.mockReturnValueOnce(resetReq.promise);
    apiMocks.setSongVideoOffset.mockReturnValueOnce(nudgeReq.promise);

    const resetCall = video.resetAuto();
    const nudgeCall = video.nudge(100);
    expect(video.offsetMs).toBe(600);

    const nudgeInfo = makeInfo({ syncOffsetMs: 600, syncSource: 'Manual' });
    nudgeReq.resolve(nudgeInfo);
    await expect(nudgeCall).resolves.toBe(true);

    resetReq.resolve(makeInfo({ syncOffsetMs: 0, syncSource: 'AutoAligned' }));
    await expect(resetCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(600);
    expect(video.info).toEqual(nudgeInfo);
  });

  it('reverts offsetMs and returns false when the latest resetAuto rejects', async () => {
    const confirmed = makeInfo({ syncOffsetMs: 300, syncSource: 'Manual' });
    const { video } = await loadedVideo(1, confirmed);
    const nudgeReq = deferred<SongVideoInfo>();
    apiMocks.setSongVideoOffset.mockReturnValueOnce(nudgeReq.promise);
    apiMocks.resetSongVideoOffset.mockRejectedValueOnce(new Error('timeout'));

    // Move offsetMs optimistically before resetAuto fails.
    const nudgeCall = video.nudge(100);
    expect(video.offsetMs).toBe(400);

    await expect(video.resetAuto()).resolves.toBe(false);
    expect(video.offsetMs).toBe(300);
    expect(video.info).toEqual(confirmed);

    nudgeReq.resolve(makeInfo({ syncOffsetMs: 400, syncSource: 'Manual' }));
    await expect(nudgeCall).resolves.toBe(true);
    expect(video.offsetMs).toBe(300);
  });

  it('cancels in-flight nudge and resetAuto mutations when load switches songs', async () => {
    const { video } = await loadedVideo(1, makeInfo({ syncOffsetMs: 100 }));
    const nudgeReq = deferred<SongVideoInfo>();
    const resetReq = deferred<SongVideoInfo>();
    apiMocks.setSongVideoOffset.mockReturnValueOnce(nudgeReq.promise);
    apiMocks.resetSongVideoOffset.mockReturnValueOnce(resetReq.promise);

    const nudgeCall = video.nudge(100);
    const resetCall = video.resetAuto();

    const song2Info = makeInfo({ syncOffsetMs: -500, syncSource: 'AutoAligned' });
    apiMocks.getSongVideoInfoUntilSettled.mockResolvedValueOnce(song2Info);
    video.load(2);
    await flushMicrotasks();

    expect(video.songId).toBe(2);
    expect(video.offsetMs).toBe(-500);

    nudgeReq.resolve(makeInfo({ syncOffsetMs: 200, syncSource: 'Manual' }));
    resetReq.reject(new Error('cancelled'));
    await expect(nudgeCall).resolves.toBe(true);
    await expect(resetCall).resolves.toBe(true);

    expect(video.songId).toBe(2);
    expect(video.offsetMs).toBe(-500);
    expect(video.info).toEqual(song2Info);
  });

  it('returns false when nudge or resetAuto is called with no loaded song', async () => {
    const video = new SongVideo();
    await expect(video.nudge(100)).resolves.toBe(false);
    await expect(video.resetAuto()).resolves.toBe(false);
    expect(apiMocks.setSongVideoOffset).not.toHaveBeenCalled();
    expect(apiMocks.resetSongVideoOffset).not.toHaveBeenCalled();
  });
});

describe('SongVideo fetch and remove', () => {
  it('returns true on fetch success and false on fetch rejection while resetting busy', async () => {
    const { video } = await loadedVideo(1, makeInfo());
    const fetching = makeInfo({ status: 'Fetching', syncOffsetMs: 0 });
    apiMocks.fetchSongVideo.mockResolvedValueOnce(fetching);

    await expect(video.fetch()).resolves.toBe(true);
    expect(video.busy).toBe(false);
    expect(video.info).toEqual(fetching);

    apiMocks.fetchSongVideo.mockRejectedValueOnce(new Error('network error'));
    await expect(video.fetch()).resolves.toBe(false);
    expect(video.busy).toBe(false);
  });

  it('clears info on remove, invalidates in-flight nudges, and preserves state on remove error', async () => {
    const initial = makeInfo({ syncOffsetMs: 200 });
    const { video } = await loadedVideo(1, initial);
    const nudgeReq = deferred<SongVideoInfo>();
    apiMocks.setSongVideoOffset.mockReturnValueOnce(nudgeReq.promise);
    apiMocks.deleteSongVideo.mockRejectedValueOnce(new Error('delete failed'));

    await expect(video.remove()).rejects.toThrow('delete failed');
    expect(video.busy).toBe(false);
    expect(video.info).toEqual(initial);
    expect(video.offsetMs).toBe(200);

    const nudgeCall = video.nudge(100);
    apiMocks.deleteSongVideo.mockResolvedValueOnce(undefined);
    await video.remove();
    expect(video.busy).toBe(false);
    expect(video.info).toBeNull();
    expect(video.offsetMs).toBe(0);

    nudgeReq.resolve(makeInfo({ syncOffsetMs: 300, syncSource: 'Manual' }));
    await expect(nudgeCall).resolves.toBe(true);
    expect(video.info).toBeNull();
    expect(video.offsetMs).toBe(0);
  });
});
