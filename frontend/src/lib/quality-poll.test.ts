import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { QualityProgress } from './api-client';
import {
  QUALITY_POLL_INTERVAL_MS,
  QUALITY_POLL_MAX_TICKS,
  createQualityPollController,
  isAbortError
} from './quality-poll';

type FakeDocument = EventTarget & { visibilityState: 'visible' | 'hidden' };

let doc: FakeDocument;

function setVisibility(state: 'visible' | 'hidden') {
  doc.visibilityState = state;
  doc.dispatchEvent(new Event('visibilitychange'));
}

function makeProgress(overrides: Partial<QualityProgress> = {}): QualityProgress {
  return {
    active: true,
    processed: 1,
    total: 10,
    aiGradingConfigured: true,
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

describe('createQualityPollController', () => {
  it('cancels polling on unmount, aborts the active signal, and emits zero post-teardown calls over 20 minutes', async () => {
    const signals: AbortSignal[] = [];
    let resolveInFlight: ((value: QualityProgress) => void) | null = null;
    let calls = 0;

    const fetchProgress = vi.fn((signal: AbortSignal) => {
      signals.push(signal);
      calls += 1;
      if (calls === 1) {
        return Promise.resolve(makeProgress({ processed: 1, total: 10 }));
      }
      return new Promise<QualityProgress>((resolve, reject) => {
        resolveInFlight = resolve;
        signal.addEventListener('abort', () => {
          reject(new DOMException('The operation was aborted.', 'AbortError'));
        });
      });
    });

    const onProgress = vi.fn();
    const onComplete = vi.fn();
    const onPollingChange = vi.fn();
    const onClearProgress = vi.fn();

    const controller = createQualityPollController({
      fetchProgress,
      onProgress,
      onComplete,
      onPollingChange,
      onClearProgress
    });

    // Tick 1 runs immediately.
    controller.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(fetchProgress).toHaveBeenCalledTimes(1);
    expect(onProgress).toHaveBeenCalledTimes(1);

    // Tick 2 starts at 2000ms and stays in flight while the component unmounts.
    await vi.advanceTimersByTimeAsync(QUALITY_POLL_INTERVAL_MS);
    expect(fetchProgress).toHaveBeenCalledTimes(2);
    const activeSignal = signals[1];
    expect(activeSignal.aborted).toBe(false);

    // Unmount teardown.
    controller.destroy();
    expect(activeSignal.aborted).toBe(true);
    expect(resolveInFlight).not.toBeNull();

    // Advance 20 minutes (1_200_000 ms) and toggle visibility: zero extra progress or overview calls.
    await vi.advanceTimersByTimeAsync(1_200_000);
    setVisibility('hidden');
    setVisibility('visible');
    await vi.advanceTimersByTimeAsync(10_000);

    expect(fetchProgress).toHaveBeenCalledTimes(2);
    expect(onProgress).toHaveBeenCalledTimes(1);
    expect(onComplete).not.toHaveBeenCalled();
    expect(onClearProgress).not.toHaveBeenCalled();
  });

  it('before-and-after 20-minute fake-timer measurement: legacy loop leaks 600 calls + overview vs 0 after teardown', async () => {
    // Baseline: the previous uncancellable 600-iteration setTimeout loop.
    const legacyFetchProgress = vi.fn(() => Promise.resolve(makeProgress()));
    const legacyLoadOverview = vi.fn(() => Promise.resolve());
    const runLegacyLoop = async () => {
      for (let i = 0; i < QUALITY_POLL_MAX_TICKS; i++) {
        const p = await legacyFetchProgress();
        if (!p.active) break;
        await new Promise((r) => setTimeout(r, QUALITY_POLL_INTERVAL_MS));
      }
      await legacyLoadOverview();
    };

    const legacyPromise = runLegacyLoop();
    await vi.advanceTimersByTimeAsync(0);
    expect(legacyFetchProgress).toHaveBeenCalledTimes(1);
    // "Unmount" after tick 1: legacy loop has no teardown handle, so advancing 20 minutes leaks all remaining ticks + overview.
    await vi.advanceTimersByTimeAsync(1_200_000);
    await legacyPromise;
    expect(legacyFetchProgress).toHaveBeenCalledTimes(QUALITY_POLL_MAX_TICKS);
    expect(legacyLoadOverview).toHaveBeenCalledTimes(1);

    // After fix: lifecycle-managed controller stops immediately on teardown.
    const signals: AbortSignal[] = [];
    const managedFetchProgress = vi.fn((signal: AbortSignal) => {
      signals.push(signal);
      return Promise.resolve(makeProgress());
    });
    const managedLoadOverview = vi.fn(() => Promise.resolve());

    const controller = createQualityPollController({
      fetchProgress: managedFetchProgress,
      onProgress: vi.fn(),
      onComplete: managedLoadOverview,
      onPollingChange: vi.fn(),
      onClearProgress: vi.fn()
    });

    controller.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(managedFetchProgress).toHaveBeenCalledTimes(1);

    // Unmount after tick 1 and advance 20 minutes.
    controller.destroy();
    await vi.advanceTimersByTimeAsync(1_200_000);

    expect(managedFetchProgress).toHaveBeenCalledTimes(1);
    expect(managedLoadOverview).not.toHaveBeenCalled();
  });

  it('pauses while the tab is hidden and catches up immediately when visible again', async () => {
    const fetchProgress = vi.fn(() => Promise.resolve(makeProgress()));
    const controller = createQualityPollController({
      fetchProgress,
      onProgress: vi.fn(),
      onComplete: vi.fn(),
      onPollingChange: vi.fn(),
      onClearProgress: vi.fn()
    });

    controller.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(fetchProgress).toHaveBeenCalledTimes(1);

    setVisibility('hidden');
    await vi.advanceTimersByTimeAsync(60_000);
    expect(fetchProgress).toHaveBeenCalledTimes(1);

    setVisibility('visible');
    await vi.advanceTimersByTimeAsync(0);
    expect(fetchProgress).toHaveBeenCalledTimes(2);

    await vi.advanceTimersByTimeAsync(QUALITY_POLL_INTERVAL_MS);
    expect(fetchProgress).toHaveBeenCalledTimes(3);

    controller.destroy();
  });

  it('keeps a single active loop on repeated start and across unmount/revisit', async () => {
    const fetchProgress = vi.fn(() => Promise.resolve(makeProgress()));
    const first = createQualityPollController({
      fetchProgress,
      onProgress: vi.fn(),
      onComplete: vi.fn(),
      onPollingChange: vi.fn(),
      onClearProgress: vi.fn()
    });

    // Repeated start calls on the same instance must not stack loops.
    first.start();
    first.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(fetchProgress).toHaveBeenCalledTimes(1);

    // Navigating away destroys the first instance; revisiting creates a second.
    first.destroy();
    const second = createQualityPollController({
      fetchProgress,
      onProgress: vi.fn(),
      onComplete: vi.fn(),
      onPollingChange: vi.fn(),
      onClearProgress: vi.fn()
    });

    second.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(fetchProgress).toHaveBeenCalledTimes(2);

    // One interval tick later, only the second instance ticks once.
    await vi.advanceTimersByTimeAsync(QUALITY_POLL_INTERVAL_MS);
    expect(fetchProgress).toHaveBeenCalledTimes(3);

    second.destroy();
  });

  it('completes and reloads overview when progress becomes inactive or reaches 600 ticks', async () => {
    // Inactive completion
    let activeCalls = 0;
    const inactiveFetch = vi.fn(() => {
      activeCalls += 1;
      return Promise.resolve(makeProgress({ active: activeCalls < 2, processed: activeCalls }));
    });
    const onComplete1 = vi.fn(() => Promise.resolve());
    const onPollingChange1 = vi.fn();
    const onClearProgress1 = vi.fn();

    const c1 = createQualityPollController({
      fetchProgress: inactiveFetch,
      onProgress: vi.fn(),
      onComplete: onComplete1,
      onPollingChange: onPollingChange1,
      onClearProgress: onClearProgress1
    });

    c1.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(onComplete1).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(QUALITY_POLL_INTERVAL_MS);
    expect(inactiveFetch).toHaveBeenCalledTimes(2);
    expect(onComplete1).toHaveBeenCalledTimes(1);
    expect(onPollingChange1).toHaveBeenNthCalledWith(1, true);
    expect(onPollingChange1).toHaveBeenNthCalledWith(2, false);
    expect(onClearProgress1).toHaveBeenCalledTimes(1);
    c1.destroy();

    // 600-tick cap completion
    const cappedFetch = vi.fn(() => Promise.resolve(makeProgress({ active: true })));
    const onComplete2 = vi.fn(() => Promise.resolve());
    const onPollingChange2 = vi.fn();
    const onClearProgress2 = vi.fn();

    const c2 = createQualityPollController({
      fetchProgress: cappedFetch,
      onProgress: vi.fn(),
      onComplete: onComplete2,
      onPollingChange: onPollingChange2,
      onClearProgress: onClearProgress2
    });

    c2.start();
    await vi.advanceTimersByTimeAsync(0);
    await vi.advanceTimersByTimeAsync((QUALITY_POLL_MAX_TICKS - 1) * QUALITY_POLL_INTERVAL_MS);

    expect(cappedFetch).toHaveBeenCalledTimes(QUALITY_POLL_MAX_TICKS);
    expect(onComplete2).toHaveBeenCalledTimes(1);
    expect(onPollingChange2).toHaveBeenLastCalledWith(false);
    expect(onClearProgress2).toHaveBeenCalledTimes(1);

    // No further ticks after cap.
    await vi.advanceTimersByTimeAsync(10_000);
    expect(cappedFetch).toHaveBeenCalledTimes(QUALITY_POLL_MAX_TICKS);
    c2.destroy();
  });

  it('stops polling and clears progress on unexpected fetch errors without calling onComplete', async () => {
    const fetchProgress = vi.fn(() => Promise.reject(new Error('network failure')));
    const onComplete = vi.fn();
    const onPollingChange = vi.fn();
    const onClearProgress = vi.fn();

    const controller = createQualityPollController({
      fetchProgress,
      onProgress: vi.fn(),
      onComplete,
      onPollingChange,
      onClearProgress
    });

    controller.start();
    await vi.advanceTimersByTimeAsync(0);

    expect(fetchProgress).toHaveBeenCalledTimes(1);
    expect(onComplete).not.toHaveBeenCalled();
    expect(onPollingChange).toHaveBeenNthCalledWith(1, true);
    expect(onPollingChange).toHaveBeenNthCalledWith(2, false);
    expect(onClearProgress).toHaveBeenCalledTimes(1);
    expect(controller.isPolling()).toBe(false);

    // No further retries after error cleanup.
    await vi.advanceTimersByTimeAsync(10_000);
    expect(fetchProgress).toHaveBeenCalledTimes(1);
    controller.destroy();
  });

  it('identifies AbortError instances reliably', () => {
    expect(isAbortError(new DOMException('Aborted', 'AbortError'))).toBe(true);
    const err = new Error('Aborted');
    err.name = 'AbortError';
    expect(isAbortError(err)).toBe(true);
    expect(isAbortError(new Error('Other'))).toBe(false);
    expect(isAbortError('AbortError')).toBe(false);
  });
});
