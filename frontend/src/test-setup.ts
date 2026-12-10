// Runs before every test file. Test files share one module cache per worker (`isolate: false`
// in vitest.config.ts), so without this a file would get the modules, singletons and mocked
// imports another file left behind. Use vi.stubGlobal / vi.stubEnv (a lint rule enforces it), reset store singletons per test.
import { afterAll, vi } from 'vitest';

vi.resetModules();

// A real timer a file leaves running fires during the next file in the worker, against that
// file's stubs: the player's stream retry, a second after a test's failed load, set the next
// file's stubbed audio session to `playback`. So a file's timers end with it. Installed once per
// worker, beneath any stub or fake clock (which restore to it), and not with vi.stubGlobal, which
// a file's own vi.unstubAllGlobals() would take away halfway through.
type Timer = ReturnType<typeof setTimeout>;
interface TimerTracking {
  live: Set<Timer>;
  clearTimeout: typeof clearTimeout;
}
const tracked = Symbol.for('musichoarder.test-timers');
const host = globalThis as typeof globalThis & { [tracked]?: TimerTracking };
if (!host[tracked]) {
  const realSetTimeout = globalThis.setTimeout;
  const realClearTimeout = globalThis.clearTimeout;
  const live = new Set<Timer>();
  const trackedSetTimeout = (
    callback: (...args: unknown[]) => void,
    delay?: number,
    ...args: unknown[]
  ) => {
    const handle: Timer = realSetTimeout(
      (...callArgs: unknown[]) => {
        live.delete(handle);
        callback(...callArgs);
      },
      delay,
      ...args
    );
    live.add(handle);
    return handle;
  };
  const trackedClearTimeout = (handle?: Timer | string | number) => {
    if (handle !== undefined) live.delete(handle as Timer);
    realClearTimeout(handle as Timer);
  };
  Object.defineProperty(globalThis, 'setTimeout', {
    value: Object.assign(trackedSetTimeout, realSetTimeout),
    writable: true,
    configurable: true
  });
  Object.defineProperty(globalThis, 'clearTimeout', {
    value: trackedClearTimeout,
    writable: true,
    configurable: true
  });
  host[tracked] = { live, clearTimeout: realClearTimeout };
}
const timers = host[tracked];

afterAll(() => {
  vi.useRealTimers();
  timers?.live.forEach((handle) => timers.clearTimeout(handle));
  timers?.live.clear();
  vi.unstubAllGlobals();
  vi.unstubAllEnvs();
  vi.restoreAllMocks();
});
