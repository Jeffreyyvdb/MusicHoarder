import { afterEach, describe, expect, it, vi } from 'vitest';
import { prefetchOnIntent, prefetchViews, whenIdle } from './lazy-views.ts';

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('prefetchOnIntent', () => {
  it('fetches nothing until the control is pointed at or focused', () => {
    const load = vi.fn(async () => ({}));
    const handlers = prefetchOnIntent(load);
    expect(load).not.toHaveBeenCalled();
    handlers.onpointerenter();
    expect(load).toHaveBeenCalledTimes(1);
    handlers.onfocus();
    expect(load).toHaveBeenCalledTimes(2);
  });

  it('leaves a failed fetch to the overlay and still fetches the other views', async () => {
    const other = vi.fn(async () => ({}));
    prefetchViews(() => Promise.reject(new Error('offline')), other);
    // An unhandled rejection here fails the run.
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(other).toHaveBeenCalledTimes(1);
  });
});

describe('whenIdle', () => {
  it('runs later without requestIdleCallback (Safari), and not at all once cancelled', () => {
    vi.useFakeTimers();
    vi.stubGlobal('requestIdleCallback', undefined);
    const ran = vi.fn();
    const cancelled = vi.fn();
    whenIdle(ran);
    whenIdle(cancelled)();
    expect(ran).not.toHaveBeenCalled();
    vi.runAllTimers();
    expect(ran).toHaveBeenCalledTimes(1);
    expect(cancelled).not.toHaveBeenCalled();
  });
});
