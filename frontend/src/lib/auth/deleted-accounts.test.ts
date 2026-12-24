import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

const ORIGIN = 'https://music.example.com';
const owner = (id: string) => `${ORIGIN}|${id}`;

/** A phone with one downloaded song for each account named, `open` being the one on screen. */
function phone(accounts: string[], open: string | null = null) {
  const device = {
    songs: new Map(accounts.map((id) => [owner(id), 1])),
    open: open && owner(open),
    cleared: [] as string[],
    failing: null as string | null
  };
  const saved = new Map<string, string>();
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => saved.get(key) ?? null,
    setItem: (key: string, value: string) => void saved.set(key, value)
  });
  vi.stubGlobal('location', new URL(`${ORIGIN}/login`));
  vi.stubGlobal('document', { hidden: false, addEventListener: () => {} });
  vi.stubGlobal('window', {
    addEventListener: () => {},
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: ['Downloads', 'Widgets', 'NativeAudio'].map((name) => ({ name, methods: [] })),
      addListener: () => {},
      nativePromise: async (plugin: string, method: string, options: { owner: string }) => {
        if (method === device.failing) throw new Error('no room');
        if (plugin === 'Widgets') device.cleared.push(plugin);
        if (plugin !== 'Downloads') return null;
        if (method === 'open') device.open = options.owner;
        if (method === 'removeAll' && device.open) device.songs.delete(device.open);
        return { songs: [], collections: [], bytes: 0, waitsForWifi: false };
      }
    }
  });
  return device;
}

const answers = (response: () => Response | Promise<Response>) => {
  const fetchMock = vi.fn(async () => response());
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
};
const named = (...accountIds: unknown[]) => answers(() => Response.json({ accountIds }));

const run = async (signedInAs: string | null) =>
  (await import('./deleted-accounts.ts')).removeDeletedAccounts(signedInAs);

beforeEach(() => vi.resetModules());
afterEach(() => vi.unstubAllGlobals());

describe('removeDeletedAccounts', () => {
  it('removes the songs of an account the server names, and no other', async () => {
    const device = phone(['gone', 'other']);
    named('gone');

    await run(null);

    expect([...device.songs.keys()]).toEqual([owner('other')]);
    expect(device.cleared).toEqual(['Widgets']);
  });

  it.each<[string, () => Response | Promise<Response>]>([
    ['an ordinary 401', () => Response.json({ error: 'unauthenticated' }, { status: 401 })],
    ['a 401 that names accounts', () => Response.json({ accountIds: ['gone'] }, { status: 401 })],
    ['a server that is restarting', () => new Response('', { status: 503 })],
    ['no connection', () => Promise.reject(new TypeError('offline'))],
    ['a Wi-Fi sign-in page', () => new Response('<html>Sign in</html>')],
    ['a server from before this', () => Response.json({ message: 'Not found' }, { status: 404 })],
    ['nobody deleted', () => Response.json({ accountIds: [] })],
    ['an answer of another shape', () => Response.json({ accountIds: 'gone' })]
  ])('keeps everything on %s', async (_, response) => {
    const device = phone(['gone']);
    answers(response);

    await run(null);

    expect(device.songs.size).toBe(1);
    expect(device.cleared).toEqual([]);
  });

  it('shows the signed-in account again, and never removes it', async () => {
    const device = phone(['gone', 'me'], 'me');
    named('gone', 'me');

    await run('me');

    expect([...device.songs.keys()]).toEqual([owner('me')]);
    expect(device.open).toBe(owner('me'));
    expect(device.cleared).toEqual([]);
  });

  it('does it once, and again after a removal that failed', async () => {
    const device = phone(['gone']);
    named('gone');

    device.failing = 'removeAll';
    await run(null);
    expect(device.songs.size).toBe(1);

    device.failing = null;
    await run(null);
    expect(device.songs.size).toBe(0);

    device.open = null;
    await run(null);
    expect(device.open).toBeNull();
  });

  it('leaves an account that signed in meanwhile alone', async () => {
    const device = phone(['gone', 'me']);
    const { downloadsStore } = await import('#lib/stores/downloads.svelte.ts');

    const removing = downloadsStore.removeAccount('gone');
    await Promise.all([downloadsStore.open('me'), removing.catch(() => {})]);

    expect(device.songs.has(owner('me'))).toBe(true);
    expect(device.open).toBe(owner('me'));
  });

  it('asks nothing in a browser', async () => {
    phone([]);
    vi.stubGlobal('window', {});
    const fetchMock = named('gone');

    await run(null);

    expect(fetchMock).not.toHaveBeenCalled();
  });
});
