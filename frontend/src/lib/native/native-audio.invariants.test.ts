import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

/**
 * The store walking along the device's trail (`NativeAudio`), as an explicit-state search: the real
 * player store and the real `NativeAudio` against a device that plays on by itself through the
 * tracks it was handed, reports late, twice, out of order, paused, or runs out. Every sequence of
 * those device events to a depth (`NATIVE_INVARIANT_DEPTH`, default 4), and after every step:
 *
 *  • the store is never ahead of the device and never moves back;
 *  • a report of where the device is (current, or repeated) brings the store exactly there;
 *  • each track the device moved on to is counted as a listen exactly once, in order;
 *  • nothing is loaded, played or paused on the device for a track it is already on.
 *
 * Sequences share one store, reset by `stop()` and a fresh pick; a sample is replayed on freshly
 * imported modules and must give identical traces.
 */

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/api-client.ts', () => ({
  coverThumbUrl: (url: string | null | undefined) => url ?? null,
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {}),
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));
vi.mock('#lib/track-list-view.svelte.ts', () => ({ artistOf: vi.fn() }));

interface Call {
  method: string;
  options: Record<string, unknown>;
}

const device = {
  calls: [] as Call[],
  listeners: new Map<string, (data: unknown) => void>()
};

vi.mock('#lib/native/shell.ts', () => ({
  isNativeShell: () => true,
  nativePlatform: () => 'ios',
  nativePlugin: () => ({
    call: async (method: string, options: Record<string, unknown> = {}) => {
      device.calls.push({ method, options });
      return {};
    },
    listen: (event: string, handler: (data: unknown) => void) => {
      device.listeners.set(event, handler);
    }
  })
}));

// eslint-disable-next-line node/no-process-env -- the deep run (invariants/player/run-deep.sh) sets the depth
const DEPTH = Number(process.env.NATIVE_INVARIANT_DEPTH ?? 0);
const ORIGIN = 'https://music.example';
const url = (id: number) => `${ORIGIN}/api/mh/songs/${id}/stream`;
const song = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  album: 'Album',
  streamUrl: `/api/mh/songs/${id}/stream`
});
const QUEUE = [1, 2, 3, 4, 5].map(song);

async function flush() {
  for (let k = 0; k < 12; k++) await Promise.resolve();
}

async function boot() {
  const { playerStore, localPlayback, initPlayer } = await import('#lib/stores/player.svelte.ts');
  const api = await import('#lib/api-client.ts');
  initPlayer();
  await flush();
  return { player: playerStore, local: localPlayback, reported: vi.mocked(api.reportSongPlayed) };
}
type Booted = Awaited<ReturnType<typeof boot>>;

const EVENTS = ['adv', 'report', 'paused', 'dup', 'stale', 'ended'] as const;
type DeviceEvent = (typeof EVENTS)[number];

function* sequences(depth: number): Generator<DeviceEvent[]> {
  if (depth === 0) {
    yield [];
    return;
  }
  for (const prefix of sequences(depth - 1)) for (const e of EVENTS) yield [...prefix, e];
}

beforeEach(() => {
  vi.resetModules();
  device.calls = [];
  device.listeners = new Map();
  vi.stubGlobal('document', {
    hidden: false,
    visibilityState: 'visible',
    addEventListener: vi.fn()
  });
  vi.stubGlobal('location', { href: `${ORIGIN}/overview` });
  vi.stubGlobal('navigator', {});
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => ({ ok: true }))
  );
  vi.stubGlobal('requestAnimationFrame', () => 1);
  vi.stubGlobal('cancelAnimationFrame', () => {});
});

afterEach(() => vi.unstubAllGlobals());

async function run(b: Booted, seq: readonly DeviceEvent[]): Promise<string[]> {
  device.calls.splice(0);
  b.player.stop();
  await flush();
  await b.player.playSong(QUEUE[0], QUEUE, 0);
  await flush();
  const loads = device.calls.filter((c) => c.method === 'loadTrack');
  const loadId = loads.at(-1)!.options.loadId as number;
  const mark = device.calls.length;
  b.reported.mockClear();

  let devIndex = 0;
  let status: 'playing' | 'paused' = 'playing';
  let ended = false;
  let lastReport: Record<string, unknown> | null = null;
  let storeIndex = 0;
  const trace: string[] = [];
  const report = (index: number, st: 'playing' | 'paused', end: boolean) => {
    const seq = Math.max(0, ...device.calls.map((c) => Number(c.options.seq ?? 0)));
    const data = {
      loadId,
      seq,
      index,
      trail: QUEUE.slice(0, index + 1).map((s) => url(s.id)),
      status: st,
      position: 5,
      duration: 200,
      ended: end
    };
    device.listeners.get('state')!(data);
    return data;
  };

  for (const [step, e] of seq.entries()) {
    const where = `[${seq.slice(0, step + 1).join(' ')}]`;
    let current = false;
    switch (e) {
      case 'adv':
        if (status === 'playing' && devIndex < QUEUE.length - 1) devIndex++;
        break;
      case 'report':
        status = 'playing';
        lastReport = report(devIndex, status, ended);
        current = true;
        break;
      case 'paused':
        status = 'paused';
        lastReport = report(devIndex, status, ended);
        current = true;
        break;
      case 'dup':
        if (lastReport) device.listeners.get('state')!(lastReport);
        current = lastReport !== null && lastReport.index === devIndex;
        break;
      case 'stale':
        if (devIndex > 0) report(devIndex - 1, 'playing', false);
        break;
      case 'ended':
        if (status === 'playing' && devIndex === QUEUE.length - 1 && !ended) {
          ended = true;
          device.listeners.get('ended')!({ loadId, index: devIndex });
        }
        break;
    }
    await flush();
    const at = b.local.state()?.queueIndex ?? -1;
    expect(at, `${where}: the store is never ahead of the device`).toBeLessThanOrEqual(devIndex);
    expect(at, `${where}: the store never moves back`).toBeGreaterThanOrEqual(storeIndex);
    storeIndex = at;
    if (current) {
      expect(at, `${where}: a report of where the device is brings the store there`).toBe(devIndex);
      expect(b.player.isPlaying, `${where}: playing as the device says`).toBe(
        lastReport!.status === 'playing'
      );
    }
    expect(
      b.reported.mock.calls.map(([id]) => id),
      `${where}: each track the device moved on to is one listen, in order`
    ).toEqual(QUEUE.slice(1, at + 1).map((s) => s.id));
    const sent = device.calls.slice(mark).map((c) => c.method);
    for (const m of ['loadTrack', 'play', 'pause', 'stop']) {
      expect(
        sent.filter((x) => x === m),
        `${where}: no ${m} for a track the device is on`
      ).toEqual([]);
    }
    trace.push(`${at}:${b.player.isPlaying}:${b.reported.mock.calls.length}`);
  }
  return trace;
}

describe('the store walking along the device trail', () => {
  const depth = DEPTH || 4;
  it(
    `follows the device exactly, every sequence of depth ${depth}`,
    async () => {
      const b = await boot();
      let n = 0;
      for (const seq of sequences(depth)) {
        await run(b, seq);
        n++;
      }
      expect(n).toBe(EVENTS.length ** depth);
    },
    DEPTH ? 7_200_000 : 60_000
  );

  it('the reset between sequences is a fresh store: identical traces on a sample', async () => {
    const all = [...sequences(5)];
    const shared = await boot();
    const sharedDevice = { calls: device.calls, listeners: device.listeners };
    let x = 3;
    for (let k = 0; k < 12; k++) {
      x = (x * 1103515245 + 12345) % 2147483648;
      const seq = all[x % all.length];
      device.calls = sharedDevice.calls;
      device.listeners = sharedDevice.listeners;
      const reused = await run(shared, seq);
      vi.resetModules();
      device.calls = [];
      device.listeners = new Map();
      const fresh = await run(await boot(), seq);
      expect(reused, seq.join(' ')).toEqual(fresh);
    }
  }, 60_000);
});
