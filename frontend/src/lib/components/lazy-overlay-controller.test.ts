import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  createLazyOverlayController,
  type LazyOverlayState
} from '#lib/components/lazy-overlay-controller.ts';

async function flushMicrotasks() {
  for (let i = 0; i < 6; i += 1) {
    await Promise.resolve();
  }
}

describe('createLazyOverlayController', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('recovers automatically from a transient failure within the bounded retry cap', async () => {
    const FakeComponent = { name: 'Recovered' };
    let attempts = 0;
    const states: LazyOverlayState[] = [];
    const onLoaded = vi.fn();
    const onExhaustedError = vi.fn();

    const controller = createLazyOverlayController({
      load: async () => {
        attempts += 1;
        if (attempts === 1) {
          throw new TypeError('Failed to fetch dynamically imported module');
        }
        return { default: FakeComponent };
      },
      maxAutoRetries: 1,
      retryDelayMs: 300,
      isOnline: () => true,
      onLoaded,
      onStateChange: (s) => states.push({ ...s }),
      onExhaustedError
    });

    controller.setActive(true);
    await flushMicrotasks();

    // Still retrying automatically: not latched as failed yet.
    expect(attempts).toBe(1);
    expect(onLoaded).not.toHaveBeenCalled();
    expect(onExhaustedError).not.toHaveBeenCalled();

    vi.advanceTimersByTime(300);
    await flushMicrotasks();

    expect(attempts).toBe(2);
    expect(onLoaded).toHaveBeenCalledWith(FakeComponent);
    expect(onExhaustedError).not.toHaveBeenCalled();
    expect(states.at(-1)?.failed).toBe(false);
  });

  it('latches failed state and marks chunk load errors once bounded retries are exhausted', async () => {
    const chunkErr = new TypeError(
      'Failed to fetch dynamically imported module: https://app.example/_app/immutable/chunks/sidebar.abc.js'
    );
    let attempts = 0;
    let latestState: LazyOverlayState = {
      failed: false,
      lastError: null,
      isChunkError: false,
      updateReady: false
    };
    const onExhaustedError = vi.fn();

    const controller = createLazyOverlayController({
      load: async () => {
        attempts += 1;
        throw chunkErr;
      },
      maxAutoRetries: 1,
      retryDelayMs: 250,
      isOnline: () => true,
      onLoaded: vi.fn(),
      onStateChange: (s) => {
        latestState = { ...s };
      },
      onExhaustedError
    });

    controller.setActive(true);
    await flushMicrotasks();
    expect(attempts).toBe(1);
    expect(latestState.failed).toBe(false);

    vi.advanceTimersByTime(250);
    await flushMicrotasks();

    expect(attempts).toBe(2);
    expect(latestState.failed).toBe(true);
    expect(latestState.isChunkError).toBe(true);
    expect(latestState.lastError).toBe(chunkErr);
    expect(onExhaustedError).toHaveBeenCalledExactlyOnceWith(chunkErr, true);

    // No further automatic retries should fire.
    vi.advanceTimersByTime(10_000);
    await flushMicrotasks();
    expect(attempts).toBe(2);
  });

  it('skips automatic timer retries while offline and retries once when coming back online', async () => {
    const FakeComponent = { name: 'Sidebar' };
    let online = false;
    let attempts = 0;
    let latestState: LazyOverlayState = {
      failed: false,
      lastError: null,
      isChunkError: false,
      updateReady: false
    };
    const onLoaded = vi.fn();
    const onExhaustedError = vi.fn();

    const controller = createLazyOverlayController({
      load: async () => {
        attempts += 1;
        if (!online) {
          throw new Error('Network offline');
        }
        return { default: FakeComponent };
      },
      maxAutoRetries: 2,
      retryDelayMs: 200,
      isOnline: () => online,
      onLoaded,
      onStateChange: (s) => {
        latestState = { ...s };
      },
      onExhaustedError
    });

    controller.setActive(true);
    await flushMicrotasks();

    // Offline: fails immediately without scheduling a retry loop.
    expect(attempts).toBe(1);
    expect(latestState.failed).toBe(true);
    expect(latestState.isChunkError).toBe(false);
    expect(onExhaustedError).toHaveBeenCalledOnce();

    vi.advanceTimersByTime(5_000);
    await flushMicrotasks();
    expect(attempts).toBe(1);

    // Browser returns online -> triggers one automatic recovery attempt.
    online = true;
    controller.handleOnline();
    await flushMicrotasks();

    expect(attempts).toBe(2);
    expect(onLoaded).toHaveBeenCalledWith(FakeComponent);
    expect(latestState.failed).toBe(false);
  });

  it('performs only a single retry on online events if the reconnect attempt also fails', async () => {
    let online = false;
    let attempts = 0;
    const onExhaustedError = vi.fn();

    const controller = createLazyOverlayController({
      load: async () => {
        attempts += 1;
        throw new Error('Still failing');
      },
      maxAutoRetries: 2,
      retryDelayMs: 100,
      isOnline: () => online,
      onLoaded: vi.fn(),
      onStateChange: vi.fn(),
      onExhaustedError
    });

    controller.setActive(true);
    await flushMicrotasks();
    expect(attempts).toBe(1);

    online = true;
    controller.handleOnline();
    await flushMicrotasks();
    expect(attempts).toBe(2);

    // Second online event without a manual retry does not loop.
    controller.handleOnline();
    vi.advanceTimersByTime(5_000);
    await flushMicrotasks();
    expect(attempts).toBe(2);

    // Explicit user retry resets the cap and tries again.
    controller.retry();
    await flushMicrotasks();
    expect(attempts).toBe(3);
  });

  it('cancels pending retry timers when deactivated or destroyed', async () => {
    let attempts = 0;
    const controller = createLazyOverlayController({
      load: async () => {
        attempts += 1;
        throw new Error('transient');
      },
      maxAutoRetries: 2,
      retryDelayMs: 500,
      isOnline: () => true,
      onLoaded: vi.fn(),
      onStateChange: vi.fn(),
      onExhaustedError: vi.fn()
    });

    controller.setActive(true);
    await flushMicrotasks();
    expect(attempts).toBe(1);

    controller.setActive(false);
    vi.advanceTimersByTime(5_000);
    await flushMicrotasks();
    expect(attempts).toBe(1);

    controller.destroy();
  });

  it('invokes onLoadStart on initial activation, reconnect, and manual retry, but not on background auto-retry', async () => {
    let online = true;
    const onLoadStart = vi.fn();
    const onExhaustedError = vi.fn();

    const controller = createLazyOverlayController({
      load: async () => {
        throw new Error('transient');
      },
      maxAutoRetries: 1,
      retryDelayMs: 200,
      isOnline: () => online,
      onLoadStart,
      onLoaded: vi.fn(),
      onStateChange: vi.fn(),
      onExhaustedError
    });

    controller.setActive(true);
    await flushMicrotasks();
    expect(onLoadStart).toHaveBeenCalledTimes(1);

    // Background auto-retry stays in the loading state and does not re-fire onLoadStart.
    vi.advanceTimersByTime(200);
    await flushMicrotasks();
    expect(onLoadStart).toHaveBeenCalledTimes(1);
    expect(onExhaustedError).toHaveBeenCalledTimes(1);

    // Online reconnect transitions from failed back to loading and fires onLoadStart.
    online = true;
    controller.handleOnline();
    await flushMicrotasks();
    expect(onLoadStart).toHaveBeenCalledTimes(2);
    expect(onExhaustedError).toHaveBeenCalledTimes(2);

    // Explicit manual retry fires onLoadStart again.
    controller.retry();
    await flushMicrotasks();
    expect(onLoadStart).toHaveBeenCalledTimes(3);

    controller.destroy();
  });

  it.each([
    { name: 'a deploy replaced the build', live: async () => true, updateReady: true },
    { name: 'the build is still live', live: async () => false, updateReady: false },
    {
      name: 'the build check itself fails',
      live: () => Promise.reject(new Error('down')),
      updateReady: false
    }
  ])('reports updateReady=$updateReady when $name', async ({ live, updateReady }) => {
    const states: LazyOverlayState[] = [];
    const onExhaustedError = vi.fn();
    const controller = createLazyOverlayController({
      load: () => Promise.reject(new TypeError('Importing a module script failed.')),
      maxAutoRetries: 0,
      isOnline: () => true,
      isNewBuildLive: live,
      onLoaded: vi.fn(),
      onStateChange: (s) => states.push(s),
      onExhaustedError
    });

    controller.setActive(true);
    await vi.advanceTimersByTimeAsync(0);

    expect(states.map((s) => [s.failed, s.updateReady])).toEqual([[true, updateReady]]);
    expect(onExhaustedError).toHaveBeenCalledOnce();
  });

  it('stays quiet when the view is closed while the build check runs', async () => {
    let answer: (live: boolean) => void = () => {};
    const onExhaustedError = vi.fn();
    const controller = createLazyOverlayController({
      load: () => Promise.reject(new Error('gone')),
      maxAutoRetries: 0,
      isNewBuildLive: () => new Promise((resolve) => (answer = resolve)),
      onLoaded: vi.fn(),
      onStateChange: vi.fn(),
      onExhaustedError
    });

    controller.setActive(true);
    await vi.advanceTimersByTimeAsync(0);
    controller.setActive(false);
    answer(true);
    await vi.advanceTimersByTimeAsync(0);

    expect(onExhaustedError).not.toHaveBeenCalled();
  });
});
