import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { LatestVersionInfo } from '#lib/api-client.ts';
import {
  createVersionUpdateController,
  VERSION_FOCUS_COOLDOWN_MS
} from './version-update-controller.svelte.ts';

let fakeWindow: EventTarget;

function triggerFocus() {
  fakeWindow.dispatchEvent(new Event('focus'));
}

const LATEST: LatestVersionInfo = {
  current: '1.0.0',
  latest: '1.1.0',
  updateAvailable: true,
  releaseUrl: 'https://github.com/Jeffreyyvdb/MusicHoarder/releases/tag/v1.1.0',
  publishedAt: '2026-12-01T00:00:00Z'
};

beforeEach(() => {
  vi.useFakeTimers();
  fakeWindow = new EventTarget();
  vi.stubGlobal('window', fakeWindow);
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('createVersionUpdateController', () => {
  it('triggers only the initial mount request across 10 focus switches within 5 minutes', async () => {
    const fetcher = vi.fn<() => Promise<LatestVersionInfo>>().mockResolvedValue(LATEST);
    const controller = createVersionUpdateController({ fetcher });

    const cleanup = controller.mount();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(controller.info).toEqual(LATEST);

    for (let i = 0; i < 10; i++) {
      await vi.advanceTimersByTimeAsync(30_000);
      triggerFocus();
    }
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Once the 30-minute cooldown elapses, the next focus event re-checks.
    await vi.advanceTimersByTimeAsync(VERSION_FOCUS_COOLDOWN_MS);
    triggerFocus();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(2);

    cleanup();
  });

  it('pauses focus refreshes while suppressed and refreshes on unsuppress only when stale', async () => {
    let suppressed = false;
    const fetcher = vi.fn<() => Promise<LatestVersionInfo>>().mockResolvedValue(LATEST);
    const controller = createVersionUpdateController({
      fetcher,
      isSuppressed: () => suppressed
    });

    const cleanup = controller.mount();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Suppress and advance past the 30-minute cooldown: focus events must not fetch while suppressed.
    suppressed = true;
    controller.onSuppressedChange(true);
    await vi.advanceTimersByTimeAsync(VERSION_FOCUS_COOLDOWN_MS + 1_000);
    triggerFocus();
    triggerFocus();
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Unsuppressing when stale refreshes once.
    suppressed = false;
    controller.onSuppressedChange(false);
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(2);

    // Suppressing and unsuppressing again while fresh does not trigger an extra request.
    suppressed = true;
    controller.onSuppressedChange(true);
    await vi.advanceTimersByTimeAsync(10_000);
    suppressed = false;
    controller.onSuppressedChange(false);
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(2);

    cleanup();
  });

  it('skips initial fetch when mounted suppressed and fetches once unsuppressed', async () => {
    let suppressed = true;
    const fetcher = vi.fn<() => Promise<LatestVersionInfo>>().mockResolvedValue(LATEST);
    const controller = createVersionUpdateController({
      fetcher,
      isSuppressed: () => suppressed
    });

    const cleanup = controller.mount();
    await Promise.resolve();
    expect(fetcher).not.toHaveBeenCalled();

    suppressed = false;
    controller.onSuppressedChange(false);
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(1);

    cleanup();
  });
});
