import { afterEach, describe, expect, it, vi } from 'vitest';
import { canChangeServer, canSetServer, changeServer, hasMethod, setServer } from './shell.ts';

afterEach(() => {
  vi.unstubAllGlobals();
});

/** The bridge Capacitor injects into a page the app shell loads, with the plugins it carries. */
function shellWith(plugins: string[]) {
  const nativePromise = vi.fn(() => Promise.resolve(undefined));
  vi.stubGlobal('window', {
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: plugins.map((name) => ({ name })),
      nativePromise,
      addListener: vi.fn()
    }
  });
  return nativePromise;
}

describe('changing the server the app loads', () => {
  it('is not offered in a browser', () => {
    vi.stubGlobal('window', {});
    expect(canChangeServer()).toBe(false);
  });

  it('is not offered by an app built before it could ask for a server', () => {
    shellWith(['NativeAudio']);
    expect(canChangeServer()).toBe(false);
  });

  it('is offered, and forgets the server through the plugin, in an app that asks', async () => {
    const nativePromise = shellWith(['NativeAudio', 'ShellServer']);
    expect(canChangeServer()).toBe(true);
    await changeServer();
    expect(nativePromise).toHaveBeenCalledWith('ShellServer', 'clearServer', {});
  });
});

describe('setting a server in-app through ShellServer.setServer', () => {
  function shellWithMethods(
    headers: { name: string; methods?: { name: string }[] }[],
    nativePromise = vi.fn(() => Promise.resolve(undefined))
  ) {
    vi.stubGlobal('window', {
      Capacitor: {
        isNativePlatform: () => true,
        getPlatform: () => 'ios',
        PluginHeaders: headers,
        nativePromise,
        addListener: vi.fn()
      }
    });
    return nativePromise;
  }

  it('is available only when ShellServer exposes setServer in PluginHeaders', () => {
    vi.stubGlobal('window', {});
    expect(canSetServer()).toBe(false);

    shellWithMethods([{ name: 'ShellServer', methods: [{ name: 'clearServer' }] }]);
    expect(canSetServer()).toBe(false);

    shellWithMethods([
      { name: 'ShellServer', methods: [{ name: 'getServer' }, { name: 'setServer' }] }
    ]);
    expect(canSetServer()).toBe(true);
  });

  it('passes the url argument to ShellServer.setServer', async () => {
    const nativePromise = shellWithMethods([
      { name: 'ShellServer', methods: [{ name: 'setServer' }] }
    ]);
    await setServer('https://music.example.com');
    expect(nativePromise).toHaveBeenCalledWith('ShellServer', 'setServer', {
      url: 'https://music.example.com'
    });
  });

  it.each(['invalid', 'unreachable', 'not_musichoarder', 'local_network'])(
    'propagates native rejection code %s unchanged',
    async (code) => {
      const failure = Object.assign(new Error(`Native error: ${code}`), { code });
      const nativePromise = vi.fn(() => Promise.reject(failure));
      shellWithMethods([{ name: 'ShellServer', methods: [{ name: 'setServer' }] }], nativePromise);
      await expect(setServer('bad.example')).rejects.toBe(failure);
    }
  );
});

describe('asking whether a build has a plugin method', () => {
  function shellWithHeaders(headers: unknown[]) {
    vi.stubGlobal('window', {
      Capacitor: { isNativePlatform: () => true, PluginHeaders: headers }
    });
  }

  it('is yes only for a method the build lists under that plugin', () => {
    shellWithHeaders([
      { name: 'NativeAudio', methods: [{ name: 'loadTrack' }, { name: 'pendingSkips' }] },
      { name: 'Widgets', methods: [{ name: 'clear' }] }
    ]);
    expect(hasMethod('NativeAudio', 'pendingSkips')).toBe(true);
    expect(hasMethod('NativeAudio', 'clearSkips')).toBe(false);
    expect(hasMethod('Widgets', 'pendingSkips')).toBe(false);
    expect(hasMethod('ShellServer', 'clearServer')).toBe(false);
  });

  it('is no for a plugin that lists no methods, and in a browser', () => {
    shellWithHeaders([{ name: 'NativeAudio' }]);
    expect(hasMethod('NativeAudio', 'loadTrack')).toBe(false);
    vi.stubGlobal('window', {});
    expect(hasMethod('NativeAudio', 'loadTrack')).toBe(false);
  });
});
