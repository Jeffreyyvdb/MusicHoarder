import { describe, expect, test } from 'bun:test';
import { readFileSync } from 'node:fs';

const HTML = readFileSync(new URL('../www/index.html', import.meta.url), 'utf8');
const SCRIPT_OPEN = '<script>';
const SCRIPT_CLOSE = '</script>';
const scriptStart = HTML.indexOf(SCRIPT_OPEN);
const scriptEnd =
  scriptStart === -1 ? -1 : HTML.indexOf(SCRIPT_CLOSE, scriptStart + SCRIPT_OPEN.length);
if (scriptStart === -1 || scriptEnd === -1) throw new Error('index.html has no inline <script>');
const INLINE_SCRIPT = HTML.slice(scriptStart + SCRIPT_OPEN.length, scriptEnd);

interface FakeElement {
  id: string;
  hidden: boolean;
  disabled: boolean;
  textContent: string;
  value: string;
  listeners: Record<string, ((event?: unknown) => void)[]>;
  addEventListener: (type: string, fn: (event?: unknown) => void) => void;
  click: () => void;
  focus: () => void;
}

function makeElement(id: string, hidden = false): FakeElement {
  const el: FakeElement = {
    id,
    hidden,
    disabled: false,
    textContent: '',
    value: '',
    listeners: {},
    addEventListener(type, fn) {
      (this.listeners[type] ??= []).push(fn);
    },
    click() {
      for (const fn of this.listeners.click ?? []) fn();
    },
    focus() {}
  };
  return el;
}

interface HarnessOptions {
  server?: string | null;
  localNetworkBlocked?: boolean;
  hasCheckServer?: boolean;
  hasDownloads?: boolean;
  musicInUse?: boolean;
  checkServerStatus?: string;
  allowLocalNetworkGranted?: boolean;
  fetchResult?: 'resolve' | 'reject';
}

async function mountShell(options: HarnessOptions = {}) {
  const {
    server = 'https://music.example.com',
    localNetworkBlocked = false,
    hasCheckServer = true,
    hasDownloads = true,
    musicInUse = false,
    checkServerStatus = 'ok',
    allowLocalNetworkGranted = true,
    fetchResult = 'resolve'
  } = options;

  const elements = {
    main: makeElement('main', false),
    downloads: makeElement('downloads', true),
    player: makeElement('player', !musicInUse),
    offline: makeElement('offline', true),
    connect: makeElement('connect', true),
    address: makeElement('address', false),
    error: makeElement('error', false),
    submit: makeElement('submit', false),
    cancel: makeElement('cancel', true),
    retry: makeElement('retry', false),
    other: makeElement('other', false),
    'offline-reason': makeElement('offline-reason', false),
    'server-name': makeElement('server-name', false),
    'downloads-reason': makeElement('downloads-reason', false),
    'downloads-retry': makeElement('downloads-retry', false),
    'downloads-other': makeElement('downloads-other', false)
  };

  const calls: { plugin: string; method: string; options: unknown }[] = [];
  const navigatedTo: string[] = [];
  const fetchCalls: string[] = [];
  const windowListeners: Record<string, (() => void)[]> = {};

  const shellMethods = [
    { name: 'getServer' },
    { name: 'setServer' },
    { name: 'clearServer' },
    ...(hasCheckServer ? [{ name: 'checkServer' }] : [])
  ];
  const headers: { name: string; methods?: { name: string }[] }[] = [
    { name: 'ShellServer', methods: shellMethods },
    ...(hasDownloads ? [{ name: 'Downloads', methods: [{ name: 'library' }] }] : [])
  ];

  const fakeWindow = {
    Capacitor: {
      PluginHeaders: headers,
      nativePromise(pluginName: string, method: string, opts: unknown) {
        calls.push({ plugin: pluginName, method, options: opts });
        if (pluginName === 'ShellServer' && method === 'getServer') {
          return Promise.resolve({ url: server, chosen: Boolean(server), localNetworkBlocked });
        }
        if (pluginName === 'ShellServer' && method === 'checkServer') {
          return Promise.resolve({ status: checkServerStatus });
        }
        if (pluginName === 'ShellServer' && method === 'allowLocalNetwork') {
          return Promise.resolve({ granted: allowLocalNetworkGranted });
        }
        return Promise.resolve({});
      }
    },
    addEventListener(type: string, fn: () => void) {
      (windowListeners[type] ??= []).push(fn);
    },
    dispatch(type: string) {
      for (const fn of windowListeners[type] ?? []) fn();
    }
  };

  const fakeDocument = {
    querySelector(selector: string) {
      return selector === 'main' ? elements.main : null;
    },
    getElementById(id: string) {
      return (elements as Record<string, FakeElement>)[id] ?? null;
    }
  };

  const fakeLocation = {
    replace(url: string) {
      navigatedTo.push(url);
    }
  };

  const fakeFetch = (url: string) => {
    fetchCalls.push(url);
    return fetchResult === 'resolve' ? Promise.resolve({}) : Promise.reject(new Error('offline'));
  };

  // Replace dynamic import('./offline.js') with a stubbed module so tests stay isolated from DOM APIs.
  const instrumented = INLINE_SCRIPT.replace(
    "import('./offline.js')",
    'Promise.resolve(__offlineModule)'
  );
  const offlineModule = {
    showDownloads: () => Promise.resolve(hasDownloads),
    isInUse: () => musicInUse
  };

  const run = new Function(
    'window',
    'document',
    'location',
    'fetch',
    '__offlineModule',
    instrumented
  );
  run(fakeWindow, fakeDocument, fakeLocation, fakeFetch, offlineModule);

  // Flush getServer() + loadMusic() microtasks.
  await flush();

  return { elements, calls, navigatedTo, fetchCalls, window: fakeWindow };
}

async function flush() {
  for (let i = 0; i < 6; i += 1) await Promise.resolve();
  await Bun.sleep(0);
}

describe('mobile/www/index.html server verification', () => {
  test('openLibrary navigates to /overview when checkServer returns ok', async () => {
    const { elements, calls, navigatedTo, fetchCalls } = await mountShell({
      checkServerStatus: 'ok'
    });
    expect(elements.downloads.hidden).toBe(false);

    elements['downloads-retry'].click();
    await flush();

    expect(calls.some((c) => c.plugin === 'ShellServer' && c.method === 'checkServer')).toBe(true);
    expect(fetchCalls).toEqual([]);
    expect(navigatedTo).toEqual(['https://music.example.com/overview']);
  });

  test('openLibrary stays on Downloads with captive-portal copy on not_musichoarder', async () => {
    const { elements, navigatedTo, fetchCalls } = await mountShell({
      checkServerStatus: 'not_musichoarder'
    });

    elements['downloads-retry'].click();
    await flush();

    expect(fetchCalls).toEqual([]);
    expect(navigatedTo).toEqual([]);
    expect(elements.downloads.hidden).toBe(false);
    expect(elements['downloads-retry'].disabled).toBe(false);
    expect(elements['downloads-retry'].textContent).toBe('Open library');
    expect(elements['downloads-reason'].textContent).toContain('non-MusicHoarder page');
  });

  test('openLibrary stays on Downloads with unreachable copy on unreachable', async () => {
    const { elements, navigatedTo } = await mountShell({
      checkServerStatus: 'unreachable'
    });

    elements['downloads-retry'].click();
    await flush();

    expect(navigatedTo).toEqual([]);
    expect(elements.downloads.hidden).toBe(false);
    expect(elements['downloads-retry'].disabled).toBe(false);
    expect(elements['downloads-reason'].textContent).toContain('Still can’t reach');
  });

  test('online event behind a captive portal does not bounce away from Downloads', async () => {
    const {
      elements,
      navigatedTo,
      window: win
    } = await mountShell({
      checkServerStatus: 'not_musichoarder',
      musicInUse: false
    });

    win.dispatch('online');
    await flush();

    expect(navigatedTo).toEqual([]);
    expect(elements.downloads.hidden).toBe(false);
    expect(elements['downloads-reason'].textContent).toContain('non-MusicHoarder page');
  });

  test('online event does not check or navigate while offline playback is active', async () => {
    const {
      calls,
      navigatedTo,
      window: win
    } = await mountShell({
      checkServerStatus: 'ok',
      musicInUse: true
    });

    win.dispatch('online');
    await flush();

    expect(calls.some((c) => c.method === 'checkServer')).toBe(false);
    expect(navigatedTo).toEqual([]);
  });

  test('retry verifies natively and stays on offline view on not_musichoarder', async () => {
    const { elements, navigatedTo } = await mountShell({
      hasDownloads: false,
      checkServerStatus: 'not_musichoarder'
    });
    expect(elements.offline.hidden).toBe(false);

    elements.retry.click();
    await flush();

    expect(navigatedTo).toEqual([]);
    expect(elements.retry.disabled).toBe(false);
    expect(elements.retry.textContent).toBe('Try again');
    expect(elements['offline-reason'].textContent).toContain('non-MusicHoarder page');
  });

  test('older native builds without checkServer in PluginHeaders never call checkServer', async () => {
    const { elements, calls, navigatedTo, fetchCalls } = await mountShell({
      hasCheckServer: false,
      fetchResult: 'reject'
    });

    elements['downloads-retry'].click();
    await flush();

    expect(calls.some((c) => c.method === 'checkServer')).toBe(false);
    expect(fetchCalls).toEqual(['https://music.example.com/manifest.webmanifest']);
    expect(navigatedTo).toEqual([]);
    expect(elements['downloads-retry'].disabled).toBe(false);
  });

  test('Change server hides #player and Back restores Downloads without #offline flash', async () => {
    const { elements } = await mountShell({
      hasDownloads: true,
      musicInUse: true
    });
    expect(elements.downloads.hidden).toBe(false);
    expect(elements.player.hidden).toBe(false);

    // Track every assignment to offline.hidden to ensure #offline never flashes.
    let offlineShown = false;
    let offlineHidden = elements.offline.hidden;
    Object.defineProperty(elements.offline, 'hidden', {
      get: () => offlineHidden,
      set: (value: boolean) => {
        offlineHidden = value;
        if (!value) offlineShown = true;
      }
    });

    elements['downloads-other'].click();
    expect(elements.connect.hidden).toBe(false);
    expect(elements.downloads.hidden).toBe(true);
    expect(elements.player.hidden).toBe(true);
    expect(elements.cancel.hidden).toBe(false);

    elements.cancel.click();
    expect(elements.connect.hidden).toBe(true);
    expect(elements.downloads.hidden).toBe(false);
    expect(elements.player.hidden).toBe(false);
    expect(offlineShown).toBe(false);

    await flush();
    expect(elements.downloads.hidden).toBe(false);
    expect(elements.player.hidden).toBe(false);
    expect(offlineShown).toBe(false);
  });

  test('Use another server from #offline still returns to #offline on Back', async () => {
    const { elements } = await mountShell({
      hasDownloads: false,
      musicInUse: false
    });
    expect(elements.offline.hidden).toBe(false);

    elements.other.click();
    expect(elements.connect.hidden).toBe(false);
    expect(elements.offline.hidden).toBe(true);

    elements.cancel.click();
    expect(elements.connect.hidden).toBe(true);
    expect(elements.offline.hidden).toBe(false);
  });
});
