import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { SkipEntry } from '#lib/skip-outbox.ts';

let taken: SkipEntry[];
let accepts: boolean;

vi.mock('#lib/skip-outbox.ts', () => ({
  adoptSkips: async (entries: SkipEntry[]) => {
    if (accepts) taken.push(...entries);
    return accepts;
  },
  skipAccount: () => 'me'
}));

const AT_MS = Date.UTC(2026, 11, 1, 10, 0, 0);
const onDevice = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  songId: 12,
  accountId: 'me',
  skippedAtMs: AT_MS,
  positionSeconds: 31.5,
  source: 'system',
  ...extra
});

function shellWith(methods: string[], pending: unknown[] = []) {
  const calls: { method: string; options: unknown }[] = [];
  const visibility: (() => void)[] = [];
  const doc = { visibilityState: 'visible' };
  vi.stubGlobal('window', {
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'android',
      PluginHeaders: [{ name: 'NativeAudio', methods: methods.map((name) => ({ name })) }],
      nativePromise: (_plugin: string, method: string, options: unknown) => {
        calls.push({ method, options });
        return Promise.resolve(method === 'pendingSkips' ? { skips: pending } : undefined);
      },
      addListener: vi.fn()
    }
  });
  vi.stubGlobal('document', {
    get visibilityState() {
      return doc.visibilityState;
    },
    addEventListener: (_: string, listener: () => void) => visibility.push(listener),
    removeEventListener: (_: string, listener: () => void) => {
      visibility.splice(visibility.indexOf(listener), 1);
    }
  });
  return {
    calls,
    of: (method: string) => calls.filter((call) => call.method === method),
    show: () => {
      doc.visibilityState = 'visible';
      for (const listener of [...visibility]) listener();
    },
    hide: () => {
      doc.visibilityState = 'hidden';
      for (const listener of [...visibility]) listener();
    }
  };
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

beforeEach(() => {
  vi.resetModules();
  taken = [];
  accepts = true;
});

afterEach(() => vi.unstubAllGlobals());

describe('collecting the device’s skips', () => {
  it('hands them to the web outbox under their own ids, then has the device forget those', async () => {
    const device = shellWith(
      ['pendingSkips', 'clearSkips'],
      [onDevice('a'), onDevice('b', { source: 'widget', positionSeconds: null })]
    );
    const { drainNativeSkips } = await import('./skips.ts');

    await drainNativeSkips();

    expect(taken).toEqual([
      {
        id: 'a',
        songId: 12,
        skippedAtUtc: '2026-12-01T10:00:00.000Z',
        positionSeconds: 31.5,
        source: 'system'
      },
      {
        id: 'b',
        songId: 12,
        skippedAtUtc: '2026-12-01T10:00:00.000Z',
        positionSeconds: null,
        source: 'widget'
      }
    ]);
    expect(device.calls.map((call) => call.method)).toEqual(['pendingSkips', 'clearSkips']);
    expect(device.of('clearSkips')[0].options).toEqual({ ids: ['a', 'b'] });
  });

  it('leaves them on the device when the outbox could not take them', async () => {
    accepts = false;
    const device = shellWith(['pendingSkips', 'clearSkips'], [onDevice('a')]);
    const { drainNativeSkips } = await import('./skips.ts');

    await drainNativeSkips();

    expect(device.of('clearSkips')).toEqual([]);
  });

  it('clears nothing when the device holds nothing: no ids would mean everything', async () => {
    const device = shellWith(['pendingSkips', 'clearSkips']);
    const { drainNativeSkips } = await import('./skips.ts');

    await drainNativeSkips();

    expect(device.of('clearSkips')).toEqual([]);
  });

  it('drops an entry it cannot read, and has the device forget it too', async () => {
    const device = shellWith(
      ['pendingSkips', 'clearSkips'],
      [onDevice('bad', { songId: 'twelve' }), onDevice('good')]
    );
    const { drainNativeSkips } = await import('./skips.ts');

    await drainNativeSkips();

    expect(taken.map((skip) => skip.id)).toEqual(['good']);
    expect(device.of('clearSkips')[0].options).toEqual({ ids: ['bad', 'good'] });
  });

  it('leaves another account’s skips on the device, for when that account is back', async () => {
    const device = shellWith(
      ['pendingSkips', 'clearSkips'],
      [onDevice('theirs', { accountId: 'someone-else' }), onDevice('mine')]
    );
    const { drainNativeSkips } = await import('./skips.ts');

    await drainNativeSkips();

    expect(taken.map((skip) => skip.id)).toEqual(['mine']);
    expect(device.of('clearSkips')[0].options).toEqual({ ids: ['mine'] });
  });

  it('drops an entry that names no account, so it cannot be sent as anyone', async () => {
    const device = shellWith(
      ['pendingSkips', 'clearSkips'],
      [onDevice('nobody', { accountId: undefined })]
    );
    const { drainNativeSkips } = await import('./skips.ts');

    await drainNativeSkips();

    expect(taken).toEqual([]);
    expect(device.of('clearSkips')[0].options).toEqual({ ids: ['nobody'] });
  });

  it('never calls a build from before the outbox: the call would not answer', async () => {
    const device = shellWith(['loadTrack', 'getState'], [onDevice('a')]);
    const { clearNativeSkips, drainNativeSkips, watchNativeSkips } = await import('./skips.ts');

    await drainNativeSkips();
    await clearNativeSkips();
    const stop = watchNativeSkips();
    device.show();
    stop();

    expect(device.calls).toEqual([]);
  });
});

describe('watching for them', () => {
  it('asks at once and each time the page is shown again, until stopped', async () => {
    const device = shellWith(['pendingSkips', 'clearSkips']);
    const { watchNativeSkips } = await import('./skips.ts');

    const stop = watchNativeSkips();
    await settle();
    expect(device.of('pendingSkips')).toHaveLength(1);

    device.hide();
    await settle();
    expect(device.of('pendingSkips')).toHaveLength(1);

    device.show();
    await settle();
    expect(device.of('pendingSkips')).toHaveLength(2);

    stop();
    device.show();
    await settle();
    expect(device.of('pendingSkips')).toHaveLength(2);
  });
});

describe('an account leaving', () => {
  it('has the device forget every skip', async () => {
    const device = shellWith(['pendingSkips', 'clearSkips', 'forgetSkips'], [onDevice('a')]);
    const { clearNativeSkips } = await import('./skips.ts');

    await clearNativeSkips();

    expect(device.calls).toEqual([{ method: 'forgetSkips', options: {} }]);
  });

  it('has the device forget the skips of one deleted account only', async () => {
    const device = shellWith(
      ['pendingSkips', 'clearSkips'],
      [onDevice('a'), onDevice('b', { accountId: 'gone' })]
    );
    const { dropNativeSkips } = await import('./skips.ts');

    await dropNativeSkips('gone');

    expect(device.of('clearSkips').map((call) => call.options)).toEqual([{ ids: ['b'] }]);
  });

  it('calls nothing on a build without forgetSkips', async () => {
    const device = shellWith(['pendingSkips', 'clearSkips'], [onDevice('a')]);
    const { clearNativeSkips } = await import('./skips.ts');

    await clearNativeSkips();

    expect(device.calls).toEqual([]);
  });
});
