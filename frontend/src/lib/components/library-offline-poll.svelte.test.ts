import { describe, expect, it, vi } from 'vitest';
import type { LibraryAvailability } from '#lib/api-client.ts';
import { useFakeVisibility } from '#lib/testing/fake-visibility.ts';
import {
  createLibraryOfflinePoller,
  LIBRARY_AVAILABILITY_BACKOFF_MS,
  LIBRARY_AVAILABILITY_DEFAULT_MS,
  LIBRARY_AVAILABILITY_OFFLINE_MS
} from './library-offline-poll.svelte.ts';

const setVisibility = useFakeVisibility();

const ONLINE: LibraryAvailability = {
  sourceAvailable: true,
  destinationAvailable: true,
  sourceDirectory: '/music/source',
  destinationDirectory: '/music/library',
  checkedAtUtc: '2026-12-12T10:00:00Z'
};
const OFFLINE: LibraryAvailability = {
  sourceAvailable: false,
  destinationAvailable: true,
  sourceDirectory: '/music/source',
  destinationDirectory: '/music/library',
  checkedAtUtc: '2026-12-12T10:00:00Z'
};

describe('createLibraryOfflinePoller', () => {
  it('polls at 30s by default, backs off to 60s after consecutive healthy checks, and resets to 15s while offline', async () => {
    const fetcher = vi.fn<() => Promise<LibraryAvailability>>().mockResolvedValue(ONLINE);
    const poller = createLibraryOfflinePoller(fetcher);

    const stop = poller.start();
    await Promise.resolve();
    await Promise.resolve();

    // Initial healthy check stays at 30s.
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(poller.intervalMs).toBe(LIBRARY_AVAILABILITY_DEFAULT_MS);
    expect(poller.availability).toEqual(ONLINE);

    // 2nd consecutive healthy check at 30s backs off to 60s.
    await vi.advanceTimersByTimeAsync(LIBRARY_AVAILABILITY_DEFAULT_MS);
    expect(fetcher).toHaveBeenCalledTimes(2);
    expect(poller.intervalMs).toBe(LIBRARY_AVAILABILITY_BACKOFF_MS);

    // At +30s (halfway through 60s backoff) no request fires.
    await vi.advanceTimersByTimeAsync(30_000);
    expect(fetcher).toHaveBeenCalledTimes(2);

    // At +60s, directory goes offline -> resets to 15s.
    fetcher.mockResolvedValue(OFFLINE);
    await vi.advanceTimersByTimeAsync(30_000);
    expect(fetcher).toHaveBeenCalledTimes(3);
    expect(poller.availability).toEqual(OFFLINE);
    expect(poller.intervalMs).toBe(LIBRARY_AVAILABILITY_OFFLINE_MS);

    // Polls every 15s while offline.
    await vi.advanceTimersByTimeAsync(LIBRARY_AVAILABILITY_OFFLINE_MS);
    expect(fetcher).toHaveBeenCalledTimes(4);

    // Reconnects -> returns to 30s, then backs off to 60s after a second consecutive healthy check.
    fetcher.mockResolvedValue(ONLINE);
    await vi.advanceTimersByTimeAsync(LIBRARY_AVAILABILITY_OFFLINE_MS);
    expect(fetcher).toHaveBeenCalledTimes(5);
    expect(poller.intervalMs).toBe(LIBRARY_AVAILABILITY_DEFAULT_MS);

    await vi.advanceTimersByTimeAsync(LIBRARY_AVAILABILITY_DEFAULT_MS);
    expect(fetcher).toHaveBeenCalledTimes(6);
    expect(poller.intervalMs).toBe(LIBRARY_AVAILABILITY_BACKOFF_MS);

    stop();
  });

  it('prevents rapid tab switching from firing faster than the active interval', async () => {
    const fetcher = vi.fn<() => Promise<LibraryAvailability>>().mockResolvedValue(ONLINE);
    const poller = createLibraryOfflinePoller(fetcher);

    const stop = poller.start();
    await Promise.resolve();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(1);

    // 5 rapid visibility returns inside the 30s interval trigger 0 extra requests.
    for (let i = 0; i < 5; i++) {
      await vi.advanceTimersByTimeAsync(3_000);
      setVisibility('hidden');
      setVisibility('visible');
    }
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Staying hidden past 30s catches up once immediately on visibility return.
    setVisibility('hidden');
    await vi.advanceTimersByTimeAsync(30_000);
    setVisibility('visible');
    await Promise.resolve();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(2);
    expect(poller.intervalMs).toBe(LIBRARY_AVAILABILITY_BACKOFF_MS);

    // Even immediately after restarting into 60s backoff, rapid tab switching stays throttled.
    await vi.advanceTimersByTimeAsync(5_000);
    setVisibility('hidden');
    setVisibility('visible');
    expect(fetcher).toHaveBeenCalledTimes(2);

    stop();
  });
});
