import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

const ORIGIN = 'https://music.example.com';
const owner = (id: string) => `${ORIGIN}|${id}`;

type Build = 'current' | 'before removeOwner';

/**
 * A phone with one downloaded song and a library snapshot for each account named, `open` being the
 * one the app shows. The page remembers all of them.
 */
function phone(accounts: string[], open: string | null = null, build: Build = 'current') {
  const saved = new Map([['mh:phone-accounts', JSON.stringify(accounts)]]);
  const device = {
    songs: new Set(accounts.map(owner)),
    snapshots: new Set(accounts.map(owner)),
    open: open && owner(open),
    /** Every account the app was told to show. */
    opened: [] as string[],
    cleared: [] as string[],
    failing: false,
    saved
  };
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => saved.get(key) ?? null,
    setItem: (key: string, value: string) => void saved.set(key, value)
  });
  vi.stubGlobal('location', new URL(`${ORIGIN}/login`));
  vi.stubGlobal('document', { hidden: false, addEventListener: () => {} });
  const methods = ['clearOfflineLibrary', ...(build === 'current' ? ['removeOwner'] : [])];
  const headers = {
    Downloads: methods.map((name) => ({ name })),
    Widgets: [],
    NativeAudio: []
  };
  vi.stubGlobal('window', {
    addEventListener: () => {},
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: Object.entries(headers).map(([name, methods]) => ({ name, methods })),
      addListener: () => {},
      nativePromise: async (plugin: string, method: string, options: { owner: string }) => {
        if (plugin === 'Widgets') device.cleared.push(plugin);
        if (plugin !== 'Downloads') return null;
        if (device.failing && method.startsWith('remove')) throw new Error('no room');
        if (method === 'open') {
          device.open = options.owner;
          device.opened.push(options.owner);
        }
        if (method === 'removeAll' && device.open) device.songs.delete(device.open);
        if (method === 'clearOfflineLibrary') {
          if (device.open !== options.owner) throw new Error('not open');
          device.snapshots.delete(options.owner);
          device.open = null;
        }
        if (method === 'removeOwner') {
          device.songs.delete(options.owner);
          device.snapshots.delete(options.owner);
          if (device.open === options.owner) device.open = null;
        }
        const library = { songs: [], collections: [], bytes: 0, waitsForWifi: false };
        return method === 'library' && device.open ? { ...library, owner: device.open } : library;
      }
    }
  });
  return device;
}

const answers = (response: (url: string) => Response | Promise<Response>) => {
  const fetchMock = vi.fn(async (url: string) => response(url));
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
};
const asked = (url: string) => new URL(url, ORIGIN).searchParams.getAll('id');
/** The server: names the deleted accounts among those it is asked about. */
const deleted = (...ids: string[]) =>
  answers((url) => Response.json({ accountIds: asked(url).filter((id) => ids.includes(id)) }));

const run = async (signedInAs: string | null) =>
  (await import('./deleted-accounts.ts')).removeDeletedAccounts(signedInAs);

beforeEach(() => vi.resetModules());
afterEach(() => vi.unstubAllGlobals());

describe('removeDeletedAccounts', () => {
  it.each<Build>(['current', 'before removeOwner'])(
    'removes the songs and the library snapshot of a deleted account, and no other (%s)',
    async (build) => {
      const device = phone(['gone', 'other'], null, build);
      deleted('gone');

      await run(null);

      expect([...device.songs]).toEqual([owner('other')]);
      expect([...device.snapshots]).toEqual([owner('other')]);
      expect(device.cleared).toEqual(['Widgets']);
    }
  );

  it.each<[string, () => Response | Promise<Response>]>([
    ['an ordinary 401', () => Response.json({ error: 'unauthenticated' }, { status: 401 })],
    ['a 401 that names accounts', () => Response.json({ accountIds: ['gone'] }, { status: 401 })],
    ['a server that is restarting', () => new Response('', { status: 503 })],
    ['no connection', () => Promise.reject(new TypeError('offline'))],
    ['a Wi-Fi sign-in page', () => new Response('<html>Sign in</html>')],
    ['a server from before this', () => Response.json({ message: 'Not found' }, { status: 404 })],
    ['nobody deleted', () => Response.json({ accountIds: [] })],
    ['an account it did not ask about', () => Response.json({ accountIds: ['stranger'] })],
    ['an answer of another shape', () => Response.json({ accountIds: 'gone' })],
    ['an empty answer', () => Response.json(null)]
  ])('keeps everything on %s', async (_, response) => {
    const device = phone(['gone']);
    answers(response);

    await run(null);

    expect(device.songs.size).toBe(1);
    expect(device.snapshots.size).toBe(1);
    expect(device.cleared).toEqual([]);
  });

  it('leaves the signed-in account open the whole time, so its downloads go on', async () => {
    const device = phone(['gone', 'me']);
    const { downloadsStore } = await import('#lib/stores/downloads.svelte.ts');
    await downloadsStore.open('me');
    const fetchMock = deleted('gone', 'me');

    await run('me');

    expect(asked(fetchMock.mock.calls[0][0])).toEqual(['gone']);
    expect([...device.songs]).toEqual([owner('me')]);
    expect(device.opened).toEqual([owner('me')]);
    expect(device.cleared).toEqual([]);
  });

  it('shows the signed-in account again on an app build that has to open the other', async () => {
    const device = phone(['gone', 'me'], 'me', 'before removeOwner');
    deleted('gone', 'me');

    await run('me');

    expect([...device.songs]).toEqual([owner('me')]);
    expect(device.open).toBe(owner('me'));
  });

  it('asks about the account the app has open when the page never remembered one', async () => {
    const device = phone(['gone'], 'gone');
    device.saved.clear();
    deleted('gone');

    await run(null);

    expect(device.songs.size).toBe(0);
    expect(device.open).toBeNull();
  });

  it('asks about an account once it was signed in here, and not after its music left', async () => {
    phone([]);
    const fetchMock = deleted();
    const { downloadsStore } = await import('#lib/stores/downloads.svelte.ts');

    await downloadsStore.open('me');
    await run(null);
    expect(asked(fetchMock.mock.calls[0][0])).toEqual(['me']);

    const device = phone(['me']);
    await downloadsStore.forget();
    device.open = null;
    await run(null);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('never asks about more accounts than the server answers for', async () => {
    phone(Array.from({ length: 25 }, (_, i) => `account-${i}`));
    const fetchMock = deleted();

    await run(null);

    expect(asked(fetchMock.mock.calls[0][0])).toHaveLength(20);
  });

  it('does it once, and again after a removal that failed', async () => {
    const device = phone(['gone']);
    const fetchMock = deleted('gone');

    device.failing = true;
    await run(null);
    expect(device.songs.size).toBe(1);

    device.failing = false;
    await run(null);
    expect(device.songs.size).toBe(0);

    await run(null);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it.each<Build>(['current', 'before removeOwner'])(
    'leaves an account that signed in meanwhile alone (%s)',
    async (build) => {
      const device = phone(['gone', 'me'], null, build);
      const { downloadsStore } = await import('#lib/stores/downloads.svelte.ts');

      const removing = downloadsStore.removeAccount('gone');
      await Promise.all([downloadsStore.open('me'), removing.catch(() => {})]);

      expect(device.songs.has(owner('me'))).toBe(true);
      expect(device.open).toBe(owner('me'));
    }
  );

  it('asks nothing in a browser', async () => {
    phone(['gone']);
    vi.stubGlobal('window', {});
    const fetchMock = deleted('gone');

    await run(null);

    expect(fetchMock).not.toHaveBeenCalled();
  });
});
