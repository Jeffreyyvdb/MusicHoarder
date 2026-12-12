import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { QualityProgress } from '#lib/api-client.ts';
import { createQualityProgressStore } from '#lib/stores/quality-progress.svelte.ts';
import { createGradingRunController, type GradingUser } from './grading-run.svelte.ts';

type FakeDocument = EventTarget & { visibilityState: 'visible' | 'hidden' };

let doc: FakeDocument;

function setVisibility(state: 'visible' | 'hidden') {
  doc.visibilityState = state;
  doc.dispatchEvent(new Event('visibilitychange'));
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

const ADMIN_USER: GradingUser = { role: 'Admin', isAdmin: true };
const DEMO_USER: GradingUser = { role: 'Demo', isAdmin: false };
const MEMBER_USER: GradingUser = { role: 'Member', isAdmin: false };

beforeEach(() => {
  vi.useFakeTimers();
  doc = Object.assign(new EventTarget(), { visibilityState: 'visible' as const });
  vi.stubGlobal('document', doc);
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('createGradingRunController', () => {
  it('hydrates active run on initial load, polls until completion, and calls onComplete', async () => {
    const fetchProgress = vi
      .fn<() => Promise<QualityProgress>>()
      .mockResolvedValueOnce({
        active: true,
        processed: 340,
        total: 1500,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      })
      .mockResolvedValueOnce({
        active: true,
        processed: 900,
        total: 1500,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      })
      .mockResolvedValueOnce({
        active: false,
        processed: 1500,
        total: 1500,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      });

    const onComplete = vi.fn();
    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      fetchProgress,
      gradeAll: vi.fn(),
      gradeOutdated: vi.fn(),
      onComplete,
      pollIntervalMs: 1000
    });

    await controller.loadProgress();

    expect(controller.active).toBe(true);
    expect(controller.running).toBe(true);
    expect(controller.canTrigger).toBe(false);
    expect(controller.progress).toEqual({ processed: 340, total: 1500 });
    expect(controller.percent).toBe(23);
    expect(controller.aiGradingConfigured).toBe(true);
    expect(controller.aiGradingEnabled).toBe(true);
    expect(controller.lastError).toBeNull();
    expect(onComplete).not.toHaveBeenCalled();

    // First poll tick updates counts while still active.
    await vi.advanceTimersByTimeAsync(1000);
    expect(fetchProgress).toHaveBeenCalledTimes(2);
    expect(controller.active).toBe(true);
    expect(controller.progress).toEqual({ processed: 900, total: 1500 });
    expect(controller.percent).toBe(60);
    expect(onComplete).not.toHaveBeenCalled();

    // Second poll tick observes active: false -> stops polling and refreshes overview.
    await vi.advanceTimersByTimeAsync(1000);
    expect(fetchProgress).toHaveBeenCalledTimes(3);
    expect(controller.active).toBe(false);
    expect(controller.running).toBe(false);
    expect(controller.progress).toBeNull();
    expect(controller.percent).toBeNull();
    expect(controller.canTrigger).toBe(true);
    expect(onComplete).toHaveBeenCalledTimes(1);

    // No further polling after completion.
    await vi.advanceTimersByTimeAsync(5000);
    expect(fetchProgress).toHaveBeenCalledTimes(3);

    controller.destroy();
  });

  it('pauses polling while hidden and catches up when visible again', async () => {
    const fetchProgress = vi
      .fn<() => Promise<QualityProgress>>()
      .mockResolvedValueOnce({
        active: true,
        processed: 10,
        total: 100,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      })
      .mockResolvedValue({
        active: true,
        processed: 50,
        total: 100,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      });

    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      fetchProgress,
      gradeAll: vi.fn(),
      gradeOutdated: vi.fn(),
      onComplete: vi.fn(),
      pollIntervalMs: 1000
    });

    await controller.loadProgress();
    expect(fetchProgress).toHaveBeenCalledTimes(1);

    setVisibility('hidden');
    await vi.advanceTimersByTimeAsync(10_000);
    expect(fetchProgress).toHaveBeenCalledTimes(1);

    setVisibility('visible');
    await Promise.resolve();
    expect(fetchProgress).toHaveBeenCalledTimes(2);
    expect(controller.progress).toEqual({ processed: 50, total: 100 });

    controller.destroy();
  });

  it('cancels polling on destroy and ignores in-flight progress responses without calling onComplete', async () => {
    const inFlightPoll = deferred<QualityProgress>();
    const fetchProgress = vi
      .fn<() => Promise<QualityProgress>>()
      .mockResolvedValueOnce({
        active: true,
        processed: 20,
        total: 100,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      })
      .mockReturnValueOnce(inFlightPoll.promise);

    const onComplete = vi.fn();
    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      fetchProgress,
      gradeAll: vi.fn(),
      gradeOutdated: vi.fn(),
      onComplete,
      pollIntervalMs: 1000
    });

    await controller.loadProgress();
    expect(controller.active).toBe(true);

    // Trigger one poll tick so a request is in flight.
    vi.advanceTimersByTime(1000);
    expect(fetchProgress).toHaveBeenCalledTimes(2);

    // Unmount while the poll request is still pending.
    controller.destroy();

    // Late completion payload arrives after unmount: must be ignored.
    inFlightPoll.resolve({
      active: false,
      processed: 100,
      total: 100,
      aiGradingConfigured: true,
      aiGradingEnabled: true,
      lastError: null
    });
    await Promise.resolve();
    await Promise.resolve();

    expect(onComplete).not.toHaveBeenCalled();

    // Advancing timers or toggling visibility never polls again.
    await vi.advanceTimersByTimeAsync(10_000);
    setVisibility('hidden');
    setVisibility('visible');
    await vi.advanceTimersByTimeAsync(5000);
    expect(fetchProgress).toHaveBeenCalledTimes(2);
  });

  it('ignores an in-flight initial loadProgress response after destroy', async () => {
    const initialLoad = deferred<QualityProgress>();
    const fetchProgress = vi.fn(() => initialLoad.promise);
    const onComplete = vi.fn();

    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      fetchProgress,
      gradeAll: vi.fn(),
      gradeOutdated: vi.fn(),
      onComplete,
      pollIntervalMs: 1000
    });

    const loadPromise = controller.loadProgress();
    controller.destroy();

    initialLoad.resolve({
      active: true,
      processed: 5,
      total: 50,
      aiGradingConfigured: true,
      aiGradingEnabled: true,
      lastError: null
    });

    expect(await loadPromise).toBeNull();
    await vi.advanceTimersByTimeAsync(5000);
    expect(fetchProgress).toHaveBeenCalledTimes(1);
    expect(onComplete).not.toHaveBeenCalled();
  });

  it('prevents duplicate triggers while queuing or while a run is active', async () => {
    const gradeAllReq = deferred<{ enqueued: number }>();
    const gradeAll = vi.fn(() => gradeAllReq.promise);
    const gradeOutdated = vi.fn(async () => ({ enqueued: 10 }));
    const fetchProgress = vi.fn(async () => ({
      active: true,
      processed: 1,
      total: 42,
      aiGradingConfigured: true,
      aiGradingEnabled: true,
      lastError: null
    }));

    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      fetchProgress,
      gradeAll,
      gradeOutdated,
      onComplete: vi.fn(),
      pollIntervalMs: 1000
    });

    const first = controller.start('all');
    expect(controller.busy).toBe(true);
    expect(controller.canTrigger).toBe(false);

    // Second trigger while POST is in flight is rejected as duplicate.
    expect(await controller.start('all')).toEqual({ status: 'duplicate' });
    expect(await controller.start('outdated')).toEqual({ status: 'duplicate' });
    expect(gradeAll).toHaveBeenCalledTimes(1);
    expect(gradeOutdated).not.toHaveBeenCalled();

    gradeAllReq.resolve({ enqueued: 42 });
    expect(await first).toEqual({ status: 'started', enqueued: 42 });
    expect(controller.busy).toBe(false);
    expect(controller.active).toBe(true);
    expect(controller.progress).toEqual({ processed: 0, total: 42 });

    // Trigger while active run is polling is also rejected as duplicate.
    expect(await controller.start('all')).toEqual({ status: 'duplicate' });
    expect(await controller.start('outdated')).toEqual({ status: 'duplicate' });
    expect(gradeAll).toHaveBeenCalledTimes(1);
    expect(gradeOutdated).not.toHaveBeenCalled();

    controller.destroy();
  });

  it('returns empty without starting polling when enqueued is 0', async () => {
    const fetchProgress = vi.fn();
    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      fetchProgress,
      gradeAll: vi.fn(async () => ({ enqueued: 0 })),
      gradeOutdated: vi.fn(),
      onComplete: vi.fn(),
      pollIntervalMs: 1000
    });

    expect(await controller.start('all')).toEqual({ status: 'empty', enqueued: 0 });
    expect(controller.active).toBe(false);
    expect(controller.busy).toBe(false);
    await vi.advanceTimersByTimeAsync(5000);
    expect(fetchProgress).not.toHaveBeenCalled();

    controller.destroy();
  });

  it('gates progress loading and grading triggers for non-admin and demo users', async () => {
    let currentUser: GradingUser = DEMO_USER;
    const fetchProgress = vi.fn();
    const gradeAll = vi.fn();
    const gradeOutdated = vi.fn();

    const controller = createGradingRunController({
      user: () => currentUser,
      fetchProgress,
      gradeAll,
      gradeOutdated,
      onComplete: vi.fn()
    });

    expect(controller.canGrade).toBe(false);
    expect(controller.canTrigger).toBe(false);
    expect(await controller.loadProgress()).toBeNull();
    expect(await controller.start('all')).toEqual({ status: 'forbidden' });
    expect(await controller.start('outdated')).toEqual({ status: 'forbidden' });
    expect(fetchProgress).not.toHaveBeenCalled();
    expect(gradeAll).not.toHaveBeenCalled();
    expect(gradeOutdated).not.toHaveBeenCalled();

    currentUser = MEMBER_USER;
    expect(controller.canGrade).toBe(false);
    expect(await controller.start('all')).toEqual({ status: 'forbidden' });

    currentUser = null;
    expect(controller.canGrade).toBe(false);
    expect(await controller.loadProgress()).toBeNull();

    currentUser = ADMIN_USER;
    expect(controller.canGrade).toBe(true);
    expect(controller.canTrigger).toBe(true);

    controller.destroy();
  });

  it('hydrates aiGradingConfigured, aiGradingEnabled, and lastError and blocks triggers when unavailable', async () => {
    const lastError = {
      code: 'out_of_credits',
      message: 'Insufficient credits',
      atUtc: '2026-12-10T10:00:00Z'
    };
    const fetchProgress = vi.fn<() => Promise<QualityProgress>>().mockResolvedValueOnce({
      active: false,
      aiGradingConfigured: true,
      aiGradingEnabled: false,
      lastError
    });
    const gradeAll = vi.fn();

    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      fetchProgress,
      gradeAll,
      gradeOutdated: vi.fn(),
      onComplete: vi.fn()
    });

    await controller.loadProgress();

    expect(controller.aiGradingConfigured).toBe(true);
    expect(controller.aiGradingEnabled).toBe(false);
    expect(controller.lastError).toEqual(lastError);
    expect(controller.canTrigger).toBe(false);
    expect(await controller.start('all')).toEqual({ status: 'unavailable' });
    expect(gradeAll).not.toHaveBeenCalled();

    controller.destroy();
  });

  it('shares one timer with qualityProgressStore during active /quality runs and steps back down on completion', async () => {
    const fetchProgress = vi
      .fn<() => Promise<QualityProgress>>()
      .mockResolvedValueOnce({
        active: false,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      })
      .mockResolvedValueOnce({
        active: true,
        processed: 10,
        total: 50,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      })
      .mockResolvedValueOnce({
        active: true,
        processed: 35,
        total: 50,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      })
      .mockResolvedValueOnce({
        active: false,
        processed: 50,
        total: 50,
        aiGradingConfigured: true,
        aiGradingEnabled: true,
        lastError: null
      });

    const store = createQualityProgressStore(fetchProgress);
    // Simulate QualityGradingErrorBanner subscribed at 30s.
    const unsubBanner = store.subscribe({ intervalMs: 30_000, pauseWhenDisabled: true });
    await Promise.resolve();
    await Promise.resolve();
    expect(fetchProgress).toHaveBeenCalledTimes(1);
    expect(store.activeIntervalMs).toBe(30_000);

    const onComplete = vi.fn();
    const controller = createGradingRunController({
      user: () => ADMIN_USER,
      progressStore: store,
      gradeAll: vi.fn(),
      gradeOutdated: vi.fn(),
      onComplete,
      pollIntervalMs: 2_000
    });

    // Opening /quality refreshes progress, sees active run, and negotiates 2s cadence on the shared store.
    await controller.loadProgress();
    expect(fetchProgress).toHaveBeenCalledTimes(2);
    expect(controller.active).toBe(true);
    expect(store.activeIntervalMs).toBe(2_000);

    // One 2s request serves both /quality and the shell banner.
    await vi.advanceTimersByTimeAsync(2_000);
    expect(fetchProgress).toHaveBeenCalledTimes(3);
    expect(controller.progress).toEqual({ processed: 35, total: 50 });

    // Next 2s tick sees completion -> calls onComplete and drops shared store back to banner's 30s.
    await vi.advanceTimersByTimeAsync(2_000);
    expect(fetchProgress).toHaveBeenCalledTimes(4);
    expect(controller.active).toBe(false);
    expect(onComplete).toHaveBeenCalledTimes(1);
    expect(store.activeIntervalMs).toBe(30_000);

    // No extra 2s polls after completion.
    await vi.advanceTimersByTimeAsync(10_000);
    expect(fetchProgress).toHaveBeenCalledTimes(4);

    controller.destroy();
    unsubBanner();
  });
});
