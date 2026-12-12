import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { poll } from './poll';

/**
 * A poll must go quiet while the page is hidden (a background tab, the installed app in the
 * background), catch up once when it is shown again, and stop for good when its owner unmounts.
 */

type FakeDocument = EventTarget & { visibilityState: 'visible' | 'hidden' };

let doc: FakeDocument;

function setVisibility(state: 'visible' | 'hidden') {
  doc.visibilityState = state;
  doc.dispatchEvent(new Event('visibilitychange'));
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

describe('poll', () => {
  it('calls on the interval while visible', () => {
    const fn = vi.fn();
    const stop = poll(fn, 1000);
    expect(fn).not.toHaveBeenCalled();
    vi.advanceTimersByTime(3000);
    expect(fn).toHaveBeenCalledTimes(3);
    stop();
  });

  it('calls once at the start when asked', () => {
    const fn = vi.fn();
    const stop = poll(fn, 1000, { immediate: true });
    expect(fn).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('stays quiet while hidden and catches up once when shown', () => {
    const fn = vi.fn();
    const stop = poll(fn, 1000);
    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(1);

    setVisibility('hidden');
    vi.advanceTimersByTime(60_000);
    expect(fn).toHaveBeenCalledTimes(1);

    setVisibility('visible');
    expect(fn).toHaveBeenCalledTimes(2);
    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(3);
    stop();
  });

  it('does not start a timer when it begins hidden, but still makes the first call', () => {
    doc.visibilityState = 'hidden';
    const fn = vi.fn();
    const stop = poll(fn, 1000, { immediate: true });
    expect(fn).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(10_000);
    expect(fn).toHaveBeenCalledTimes(1);
    setVisibility('visible');
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('a repeated visible event does not double the timer', () => {
    const fn = vi.fn();
    const stop = poll(fn, 1000);
    setVisibility('visible');
    setVisibility('visible');
    expect(fn).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(1);
    stop();
  });

  it('stops for good, whatever the page does afterwards', () => {
    const fn = vi.fn();
    const stop = poll(fn, 1000);
    stop();
    vi.advanceTimersByTime(5000);
    setVisibility('hidden');
    setVisibility('visible');
    vi.advanceTimersByTime(5000);
    expect(fn).not.toHaveBeenCalled();
  });

  it('is a no-op on the server', () => {
    vi.stubGlobal('document', undefined);
    const fn = vi.fn();
    const stop = poll(fn, 1000, { immediate: true });
    vi.advanceTimersByTime(5000);
    expect(fn).not.toHaveBeenCalled();
    stop();
  });

  it('skips interval ticks while a prior async poll is still in flight', async () => {
    let resolveFirst!: () => void;
    let calls = 0;
    const fn = vi.fn(() => {
      calls++;
      if (calls === 1) {
        return new Promise<void>((resolve) => {
          resolveFirst = resolve;
        });
      }
      return Promise.resolve();
    });

    const stop = poll(fn, 1000);
    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(1);

    // Response takes 3 * intervalMs: ticks at 2000ms and 3000ms must be skipped.
    vi.advanceTimersByTime(2000);
    expect(fn).toHaveBeenCalledTimes(1);

    resolveFirst();
    await Promise.resolve();

    // Next scheduled tick runs normally after settlement.
    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('skips visibilitychange catch-up while a prior async poll is pending', async () => {
    let resolveFirst!: () => void;
    const fn = vi.fn(
      () =>
        new Promise<void>((resolve) => {
          resolveFirst = resolve;
        })
    );

    const stop = poll(fn, 1000, { immediate: true });
    expect(fn).toHaveBeenCalledTimes(1);

    setVisibility('hidden');
    setVisibility('visible');
    expect(fn).toHaveBeenCalledTimes(1);

    resolveFirst();
    await Promise.resolve();

    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('clears inFlight when a returned Promise rejects without unhandled rejections', async () => {
    let rejectFirst!: (err: Error) => void;
    let calls = 0;
    const fn = vi.fn(() => {
      calls++;
      if (calls === 1) {
        return new Promise<void>((_, reject) => {
          rejectFirst = reject;
        });
      }
      return Promise.resolve();
    });

    const stop = poll(fn, 1000);
    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(1);

    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(1);

    rejectFirst(new Error('network down'));
    await Promise.resolve();

    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('clears inFlight when fn throws synchronously so subsequent ticks still run', () => {
    let calls = 0;
    const fn = vi.fn(() => {
      calls++;
      if (calls === 1) throw new Error('boom');
    });

    const stop = poll(fn, 1000);
    expect(() => vi.advanceTimersByTime(1000)).toThrow('boom');
    expect(fn).toHaveBeenCalledTimes(1);

    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('skips re-entrant invocations triggered synchronously inside fn', () => {
    let calls = 0;
    const fn = vi.fn(() => {
      calls++;
      if (calls === 1) {
        setVisibility('hidden');
        setVisibility('visible');
      }
    });

    const stop = poll(fn, 1000, { immediate: true });
    expect(fn).toHaveBeenCalledTimes(1);

    vi.advanceTimersByTime(1000);
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('keeps concurrent calls at 1 over 10 interval ticks for a slow 10x response', async () => {
    const intervalMs = 1000;
    const responseMs = 10 * intervalMs;

    // Baseline without an in-flight guard: 10 ticks launch 10 overlapping requests.
    let unguardedActive = 0;
    let unguardedMaxConcurrent = 0;
    const unguardedTimers: ReturnType<typeof setTimeout>[] = [];
    const unguardedInterval = setInterval(() => {
      unguardedActive++;
      unguardedMaxConcurrent = Math.max(unguardedMaxConcurrent, unguardedActive);
      unguardedTimers.push(
        setTimeout(() => {
          unguardedActive--;
        }, responseMs)
      );
    }, intervalMs);
    vi.advanceTimersByTime(10 * intervalMs);
    clearInterval(unguardedInterval);
    for (const t of unguardedTimers) clearTimeout(t);
    expect(unguardedMaxConcurrent).toBe(10);

    // With poll()'s in-flight guard: 10 ticks over the same slow 10x response stay at 1 concurrent call.
    let active = 0;
    let maxConcurrent = 0;
    let totalCalls = 0;
    const stop = poll(
      () =>
        new Promise<void>((resolve) => {
          totalCalls++;
          active++;
          maxConcurrent = Math.max(maxConcurrent, active);
          setTimeout(() => {
            active--;
            resolve();
          }, responseMs);
        }),
      intervalMs
    );

    // Advance 10 ticks: call #1 starts at t=1000ms and settles at t=11000ms.
    vi.advanceTimersByTime(10 * intervalMs);
    expect(totalCalls).toBe(1);
    expect(maxConcurrent).toBe(1);
    expect(active).toBe(1);

    // Advance past settlement so call #1 finishes and the next tick launches call #2.
    await vi.advanceTimersByTimeAsync(2 * intervalMs);
    expect(totalCalls).toBe(2);
    expect(maxConcurrent).toBe(1);
    stop();
  });

  it('skips visibility-return catch-up inside visibilityCooldownMs and catches up once elapsed', () => {
    const fn = vi.fn();
    const stop = poll(fn, 30_000, { immediate: true, visibilityCooldownMs: 30_000 });
    expect(fn).toHaveBeenCalledTimes(1);

    // Rapid tab switches within 30s do not trigger extra calls.
    for (let i = 0; i < 5; i++) {
      vi.advanceTimersByTime(2_000);
      setVisibility('hidden');
      setVisibility('visible');
    }
    expect(fn).toHaveBeenCalledTimes(1);

    // Staying hidden past the 30s cooldown triggers a catch-up immediately on return.
    setVisibility('hidden');
    vi.advanceTimersByTime(30_000);
    setVisibility('visible');
    expect(fn).toHaveBeenCalledTimes(2);
    stop();
  });

  it('honors initial lastRunAt when restarting a poll with visibilityCooldownMs', () => {
    const fn = vi.fn();
    const now = Date.now();
    const stop = poll(fn, 60_000, {
      immediate: false,
      visibilityCooldownMs: 60_000,
      lastRunAt: now
    });

    vi.advanceTimersByTime(5_000);
    setVisibility('hidden');
    setVisibility('visible');
    expect(fn).not.toHaveBeenCalled();

    setVisibility('hidden');
    vi.advanceTimersByTime(55_000);
    setVisibility('visible');
    expect(fn).toHaveBeenCalledTimes(1);
    stop();
  });
});
