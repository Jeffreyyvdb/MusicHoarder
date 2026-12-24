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
