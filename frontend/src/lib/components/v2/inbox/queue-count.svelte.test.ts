import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import { publishQueueCount, type QueueCountCallback } from './queue-count.svelte';

describe('publishQueueCount', () => {
  it('emits null while loading regardless of count', () => {
    const oncount = vi.fn<QueueCountCallback>();
    let loading = $state(true);
    const error = $state<string | null>(null);
    let count = $state(0);

    const cleanup = $effect.root(() => {
      publishQueueCount({
        loading: () => loading,
        error: () => error,
        count: () => count,
        oncount: () => oncount
      });

      flushSync();
      expect(oncount).toHaveBeenCalledTimes(1);
      expect(oncount).toHaveBeenLastCalledWith(null);

      count = 12;
      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(null);

      loading = false;
      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(12);
    });

    cleanup();
  });

  it('emits null instead of 0 when the initial load fails', () => {
    const oncount = vi.fn<QueueCountCallback>();
    let loading = $state(true);
    let error = $state<string | null>(null);
    const count = $state(0);

    const cleanup = $effect.root(() => {
      publishQueueCount({
        loading: () => loading,
        error: () => error,
        count: () => count,
        oncount: () => oncount
      });

      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(null);

      // Initial fetch fails: loading clears, error is set, items remain empty (0).
      error = 'Failed to load queue';
      loading = false;
      flushSync();

      expect(oncount).toHaveBeenLastCalledWith(null);
      expect(oncount).not.toHaveBeenCalledWith(0);
    });

    cleanup();
  });

  it('publishes the real count when a failed queue recovers on retry', () => {
    const received: (number | null)[] = [];
    let cachedBadge: number | null = 7;
    const oncount: QueueCountCallback = (n) => {
      received.push(n);
      if (n != null) cachedBadge = n;
    };

    let loading = $state(true);
    let error = $state<string | null>(null);
    let count = $state(0);

    const cleanup = $effect.root(() => {
      publishQueueCount({
        loading: () => loading,
        error: () => error,
        count: () => count,
        oncount: () => oncount
      });

      // Initial load starts.
      flushSync();
      expect(cachedBadge).toBe(7);

      // Initial load fails: cached badge must remain 7.
      error = '503 Service Unavailable';
      loading = false;
      flushSync();
      expect(cachedBadge).toBe(7);
      expect(received.at(-1)).toBeNull();

      // User clicks Retry: loading resumes, error clears.
      loading = true;
      error = null;
      flushSync();
      expect(cachedBadge).toBe(7);
      expect(received.at(-1)).toBeNull();

      // Retry succeeds with 4 items: badge updates immediately.
      count = 4;
      loading = false;
      flushSync();
      expect(cachedBadge).toBe(4);
      expect(received.at(-1)).toBe(4);
    });

    cleanup();
  });

  it('publishes 0 for a genuinely empty healthy queue and when the last item is cleared', () => {
    const oncount = vi.fn<QueueCountCallback>();
    let loading = $state(true);
    const error = $state<string | null>(null);
    let count = $state(0);

    const cleanup = $effect.root(() => {
      publishQueueCount({
        loading: () => loading,
        error: () => error,
        count: () => count,
        oncount: () => oncount
      });

      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(null);

      // Healthy empty load emits 0.
      loading = false;
      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(0);

      // Queue gains an item, then the user clears the last item -> emits 0 again.
      count = 1;
      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(1);

      count = 0;
      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(0);
    });

    cleanup();
  });

  it('does not re-run when oncount identity changes or writes reactive state', () => {
    let parentState = $state<number | null>(null);
    const first = vi.fn<QueueCountCallback>((n) => {
      // Simulate a parent that reads and writes reactive state inside oncount.
      void parentState;
      parentState = n;
    });
    const second = vi.fn<QueueCountCallback>((n) => {
      void parentState;
      parentState = n;
    });

    let loading = $state(false);
    const error = $state<string | null>(null);
    let count = $state(3);
    let callback = $state<QueueCountCallback | undefined>(first);

    const cleanup = $effect.root(() => {
      publishQueueCount({
        loading: () => loading,
        error: () => error,
        count: () => count,
        oncount: () => callback
      });

      flushSync();
      expect(first).toHaveBeenCalledExactlyOnceWith(3);
      expect(parentState).toBe(3);

      // Replacing the callback identity must not re-trigger the effect.
      callback = second;
      flushSync();
      expect(first).toHaveBeenCalledTimes(1);
      expect(second).not.toHaveBeenCalled();

      // Mutating parent state read inside the callback must not re-trigger the effect.
      parentState = 99;
      flushSync();
      expect(second).not.toHaveBeenCalled();

      // Subsequent queue state changes invoke the latest callback identity.
      count = 2;
      flushSync();
      expect(second).toHaveBeenCalledExactlyOnceWith(2);
      expect(parentState).toBe(2);

      // Loading transition also invokes the latest callback.
      loading = true;
      flushSync();
      expect(second).toHaveBeenCalledTimes(2);
      expect(second).toHaveBeenLastCalledWith(null);
    });

    cleanup();
  });

  it('is a safe no-op when oncount is omitted or undefined', () => {
    let loading = $state(true);
    let count = $state(0);

    const cleanup = $effect.root(() => {
      publishQueueCount({
        loading: () => loading,
        error: () => null,
        count: () => count
      });

      publishQueueCount({
        loading: () => loading,
        error: () => null,
        count: () => count,
        oncount: () => undefined
      });

      expect(() => {
        flushSync();
        loading = false;
        count = 5;
        flushSync();
      }).not.toThrow();
    });

    cleanup();
  });
});
