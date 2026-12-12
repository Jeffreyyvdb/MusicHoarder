import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { QualityProgress } from '#lib/api-client.ts';
import { createQualityProgressStore } from './quality-progress.svelte.ts';

type FakeDocument = EventTarget & { visibilityState: 'visible' | 'hidden' };

let doc: FakeDocument;

function setVisibility(state: 'visible' | 'hidden') {
  doc.visibilityState = state;
  doc.dispatchEvent(new Event('visibilitychange'));
}

function makeProgress(overrides: Partial<QualityProgress> = {}): QualityProgress {
  return {
    active: false,
    aiGradingConfigured: true,
    aiGradingEnabled: true,
    lastError: null,
    ...overrides
  };
}

beforeEach(() => {
  vi.useFakeTimers();
  doc = Object.assign(new EventTarget(), { visibilityState: 'visible' as const });
  vi.stubGlobal('document', doc);
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('createQualityProgressStore', () => {
  it('pauses steady-state polling after the initial fetch when AI grading is disabled or unconfigured', async () => {
    const fetcher = vi
      .fn<() => Promise<QualityProgress>>()
      .mockResolvedValue(makeProgress({ aiGradingEnabled: false }));
    const store = createQualityProgressStore(fetcher);

    const unsub = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    await Promise.resolve();
    await Promise.resolve();

    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(store.loaded).toBe(true);
    expect(store.aiGradingEnabled).toBe(false);
    expect(store.activeIntervalMs).toBeNull();

    // Idle for 5 minutes: zero additional steady-state requests.
    await vi.advanceTimersByTimeAsync(5 * 60_000);
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Explicit refresh after Settings enables AI grading resumes 30s steady-state polling.
    fetcher.mockResolvedValue(makeProgress({ aiGradingEnabled: true }));
    await store.refresh();
    expect(fetcher).toHaveBeenCalledTimes(2);
    expect(store.activeIntervalMs).toBe(30_000);

    await vi.advanceTimersByTimeAsync(30_000);
    expect(fetcher).toHaveBeenCalledTimes(3);

    // Unconfigured also pauses steady-state polling.
    fetcher.mockResolvedValue(makeProgress({ aiGradingConfigured: false }));
    await vi.advanceTimersByTimeAsync(30_000);
    expect(fetcher).toHaveBeenCalledTimes(4);
    expect(store.activeIntervalMs).toBeNull();

    await vi.advanceTimersByTimeAsync(2 * 60_000);
    expect(fetcher).toHaveBeenCalledTimes(4);

    unsub();
  });

  it('negotiates one timer at the shortest active subscriber interval (30s -> 8s -> 2s -> 30s)', async () => {
    const fetcher = vi.fn<() => Promise<QualityProgress>>().mockResolvedValue(makeProgress());
    const store = createQualityProgressStore(fetcher);

    // Banner subscribes at 30s.
    const unsubBanner = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    await Promise.resolve();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(store.activeIntervalMs).toBe(30_000);

    // /pipeline subscribes at 8s within 2s of banner fetch: reuses fresh snapshot, runs ONE 8s timer.
    await vi.advanceTimersByTimeAsync(2_000);
    const unsubPipeline = store.subscribe({ intervalMs: 8_000 });
    expect(store.activeIntervalMs).toBe(8_000);
    expect(fetcher).toHaveBeenCalledTimes(1);

    await vi.advanceTimersByTimeAsync(16_000);
    expect(fetcher).toHaveBeenCalledTimes(3);

    // Active /quality run subscribes at 2s: single timer steps up to 2s.
    const unsubQuality = store.subscribe({ intervalMs: 2_000, immediate: false });
    expect(store.activeIntervalMs).toBe(2_000);

    await vi.advanceTimersByTimeAsync(6_000);
    expect(fetcher).toHaveBeenCalledTimes(6);

    // /quality finishes -> steps back down to /pipeline's 8s.
    unsubQuality();
    expect(store.activeIntervalMs).toBe(8_000);

    await vi.advanceTimersByTimeAsync(8_000);
    expect(fetcher).toHaveBeenCalledTimes(7);

    // Leave /pipeline -> steps back down to banner's 30s.
    unsubPipeline();
    expect(store.activeIntervalMs).toBe(30_000);

    await vi.advanceTimersByTimeAsync(30_000);
    expect(fetcher).toHaveBeenCalledTimes(8);

    // Banner suppressed/unmounted -> stops polling completely.
    unsubBanner();
    expect(store.activeIntervalMs).toBeNull();
    await vi.advanceTimersByTimeAsync(120_000);
    expect(fetcher).toHaveBeenCalledTimes(8);
  });

  it('keeps faster route subscriber polling even when AI grading is disabled', async () => {
    const fetcher = vi
      .fn<() => Promise<QualityProgress>>()
      .mockResolvedValue(makeProgress({ aiGradingEnabled: false }));
    const store = createQualityProgressStore(fetcher);

    const unsubBanner = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    await Promise.resolve();
    await Promise.resolve();
    expect(store.activeIntervalMs).toBeNull();

    // Opening /pipeline activates 8s polling despite banner being paused.
    const unsubPipeline = store.subscribe({ intervalMs: 8_000 });
    expect(store.activeIntervalMs).toBe(8_000);

    await vi.advanceTimersByTimeAsync(8_000);
    expect(fetcher).toHaveBeenCalledTimes(2);

    // Leaving /pipeline returns to paused state (0 steady-state requests).
    unsubPipeline();
    expect(store.activeIntervalMs).toBeNull();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(fetcher).toHaveBeenCalledTimes(2);

    unsubBanner();
  });

  it('deduplicates concurrent refresh() calls into one in-flight request', async () => {
    let resolveReq!: (value: QualityProgress) => void;
    const fetcher = vi.fn(
      () =>
        new Promise<QualityProgress>((resolve) => {
          resolveReq = resolve;
        })
    );
    const store = createQualityProgressStore(fetcher);

    const p1 = store.refresh();
    const p2 = store.refresh();
    expect(fetcher).toHaveBeenCalledTimes(1);

    const payload = makeProgress({ active: true, processed: 5, total: 10 });
    resolveReq(payload);

    expect(await p1).toEqual(payload);
    expect(await p2).toEqual(payload);
    expect(store.data).toEqual(payload);
  });

  it('enforces visibility-return cooldown equal to the active interval', async () => {
    const fetcher = vi.fn<() => Promise<QualityProgress>>().mockResolvedValue(makeProgress());
    const store = createQualityProgressStore(fetcher);

    const unsub = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    await Promise.resolve();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Rapid tab switching within 30s does not fire back-to-back requests.
    for (let i = 0; i < 6; i++) {
      await vi.advanceTimersByTimeAsync(2_000);
      setVisibility('hidden');
      setVisibility('visible');
    }
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Staying hidden past 30s catches up once on return.
    setVisibility('hidden');
    await vi.advanceTimersByTimeAsync(30_000);
    setVisibility('visible');
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(2);

    unsub();
  });

  it('refreshes on re-subscribe only when stale (supporting banner suppression)', async () => {
    const fetcher = vi.fn<() => Promise<QualityProgress>>().mockResolvedValue(makeProgress());
    const store = createQualityProgressStore(fetcher);

    const unsub1 = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    await Promise.resolve();
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Suppressed for 5s -> pauses polling, re-subscribing while still fresh avoids extra request.
    unsub1();
    await vi.advanceTimersByTimeAsync(5_000);
    const unsub2 = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    expect(fetcher).toHaveBeenCalledTimes(1);

    // Suppressed for 35s -> stale when unsuppressed, refreshes immediately.
    unsub2();
    await vi.advanceTimersByTimeAsync(35_000);
    const unsub3 = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledTimes(2);

    unsub3();
  });
});
