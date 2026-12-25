import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PushConfig, PushDevice } from '#lib/api-client.ts';

const api = vi.hoisted(() => ({
  fetchPushConfig: vi.fn<() => Promise<PushConfig>>(),
  savePushDevice: vi.fn<(device: PushDevice) => Promise<void>>(),
  removePushDevice: vi.fn<(token: string) => Promise<void>>(),
  savePushSubscription: vi.fn(),
  removePushSubscription: vi.fn()
}));
vi.mock('#lib/api/push.ts', () => api);

import {
  disablePush,
  enablePush,
  forgetPushOnSignOut,
  pushState,
  pushStatus,
  setAppBadge,
  syncPush
} from '#lib/push/web-push.ts';
import { onPushOpened, parseOpened } from './push.ts';

const USER = 'user-1';
const TOKEN = 'ab'.repeat(32);
const BUNDLE = 'com.musichoarder.app';

function makeStorage(initial: Record<string, string> = {}) {
  const store = new Map(Object.entries(initial));
  return {
    getItem: (key: string) => store.get(key) ?? null,
    setItem: (key: string, value: string) => void store.set(key, value)
  };
}

interface Phone {
  permission: 'prompt' | 'granted' | 'denied';
  /** What the person answers when iOS asks. */
  answer: 'granted' | 'denied';
  bundleId: string;
  opened: { url: string | null; userId?: string | null } | null;
}

/** The iPhone app: Capacitor's bridge with the `Push` plugin behind it, and what iOS would do. */
function iphoneApp(start: Partial<Phone> = {}, storage: Record<string, string> = {}) {
  const phone: Phone = {
    permission: 'prompt',
    answer: 'granted',
    bundleId: BUNDLE,
    opened: null,
    ...start
  };
  const calls: string[] = [];
  const badges: unknown[] = [];
  const listeners: (() => void)[] = [];
  const visibility: (() => void)[] = [];
  const nativePromise = (plugin: string, method: string, options?: { count?: number }) => {
    if (plugin !== 'Push') return Promise.resolve(undefined);
    calls.push(method);
    switch (method) {
      case 'status':
        return Promise.resolve({ permission: phone.permission, bundleId: phone.bundleId });
      case 'register':
        if (phone.permission === 'prompt') phone.permission = phone.answer;
        return Promise.resolve(
          phone.permission === 'granted'
            ? {
                permission: 'granted',
                token: TOKEN,
                environment: 'development',
                bundleId: phone.bundleId
              }
            : { permission: 'denied' }
        );
      case 'setBadge':
        badges.push(options?.count);
        return Promise.resolve(undefined);
      case 'takeOpened': {
        const opened = phone.opened ?? { url: null };
        phone.opened = null;
        return Promise.resolve(opened);
      }
      default:
        return Promise.reject(new Error(`no such method: ${method}`));
    }
  };
  vi.stubGlobal('window', {
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: [
        {
          name: 'Push',
          methods: ['status', 'register', 'setBadge', 'takeOpened'].map((name) => ({ name }))
        }
      ],
      nativePromise,
      addListener: (_plugin: string, _event: string, cb: () => void) => listeners.push(cb)
    }
  });
  vi.stubGlobal('document', {
    visibilityState: 'visible',
    addEventListener: (_: string, cb: () => void) => visibility.push(cb),
    removeEventListener: (_: string, cb: () => void) => {
      visibility.splice(visibility.indexOf(cb), 1);
    }
  });
  vi.stubGlobal('localStorage', makeStorage(storage));
  return {
    phone,
    calls,
    badges,
    nudge: () => listeners.forEach((listener) => listener()),
    becomeVisible: () => visibility.forEach((listener) => listener())
  };
}

const ON = { 'mh:push:user-1': 'on', 'mh:push:apns-token': TOKEN };

beforeEach(() => {
  Object.values(api).forEach((mock) => mock.mockReset());
  api.fetchPushConfig.mockResolvedValue({ enabled: true, apns: { bundleId: BUNDLE } });
  api.savePushDevice.mockResolvedValue(undefined);
  api.removePushDevice.mockResolvedValue(undefined);
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('turning notifications on in the iPhone app', () => {
  it('asks iOS, saves the device for the account and reads as on from then', async () => {
    const app = iphoneApp();
    expect(await pushState(USER)).toBe('off');

    expect(await enablePush(USER)).toBe('on');

    expect(api.savePushDevice).toHaveBeenCalledWith({
      token: TOKEN,
      environment: 'development',
      bundleId: BUNDLE,
      userId: USER
    });
    expect(app.phone.permission).toBe('granted');
    expect(await pushState(USER)).toBe('on');
    expect(await pushState('another-account')).toBe('off');
  });

  it('reads as blocked when the person refuses, and saves nothing', async () => {
    iphoneApp({ answer: 'denied' });

    expect(await enablePush(USER)).toBe('denied');

    expect(api.savePushDevice).not.toHaveBeenCalled();
    expect(await pushState(USER)).toBe('denied');
  });

  it('is unavailable, without spending the iOS prompt, on a server with no APNs key', async () => {
    const app = iphoneApp();
    api.fetchPushConfig.mockResolvedValue({ enabled: true, publicKey: 'vapid', apns: null });

    expect(await pushState(USER)).toBe('unavailable');
    expect(await enablePush(USER)).toBe('unavailable');

    expect(app.calls).not.toContain('register');
    expect(app.phone.permission).toBe('prompt');
  });

  it('is unavailable in a build the server does not push to', async () => {
    const app = iphoneApp({ bundleId: 'com.example.fork' });

    expect(await pushState(USER)).toBe('unavailable');
    expect(await enablePush(USER)).toBe('unavailable');

    expect(app.calls).not.toContain('register');
    expect(api.savePushDevice).not.toHaveBeenCalled();
  });

  it('is unavailable, without spending the iOS prompt, when the account has no eligible app alert categories', async () => {
    const app = iphoneApp();
    api.fetchPushConfig.mockResolvedValue({
      enabled: true,
      apns: { bundleId: BUNDLE },
      appAlertCategories: []
    });

    expect(await pushStatus(USER)).toEqual({ state: 'unavailable', appAlertCategories: [] });
    expect(await pushState(USER)).toBe('unavailable');
    expect(await enablePush(USER)).toBe('unavailable');

    expect(app.calls).not.toContain('register');
    expect(app.phone.permission).toBe('prompt');
    expect(api.savePushDevice).not.toHaveBeenCalled();
  });

  it('surfaces eligible app alert categories alongside the push state', async () => {
    iphoneApp({ permission: 'granted' }, ON);
    api.fetchPushConfig.mockResolvedValue({
      enabled: true,
      apns: { bundleId: BUNDLE },
      appAlertCategories: ['releases', 'admin']
    });

    expect(await pushStatus(USER)).toEqual({
      state: 'on',
      appAlertCategories: ['releases', 'admin']
    });
  });

  it('does not save the device on start when the account has no eligible app alert categories', async () => {
    iphoneApp({ permission: 'granted' }, ON);
    api.fetchPushConfig.mockResolvedValue({
      enabled: true,
      apns: { bundleId: BUNDLE },
      appAlertCategories: []
    });

    await syncPush(USER);

    expect(api.savePushDevice).not.toHaveBeenCalled();
  });

  it('is unavailable rather than broken while the server cannot be asked', async () => {
    iphoneApp({ permission: 'granted' }, ON);
    api.fetchPushConfig.mockRejectedValue(new Error('offline'));

    expect(await pushState(USER)).toBe('unavailable');
  });

  it('stays off, with the account not marked as on, when the device could not be saved', async () => {
    iphoneApp();
    api.savePushDevice.mockRejectedValue(new Error('Could not turn on notifications.'));

    await expect(enablePush(USER)).rejects.toThrow('Could not turn on notifications.');

    expect(await pushState(USER)).toBe('off');
  });
});

describe('keeping the app registered', () => {
  it('saves the device again on start for an account that has notifications on', async () => {
    iphoneApp({ permission: 'granted' }, ON);

    await syncPush(USER);

    // Named, so a save that arrives after a switch to another account is refused by the server.
    expect(api.savePushDevice).toHaveBeenCalledWith(
      expect.objectContaining({ token: TOKEN, userId: USER })
    );
  });

  it('never prompts on start', async () => {
    const app = iphoneApp({ permission: 'prompt' }, ON);

    await syncPush(USER);

    expect(app.calls).not.toContain('register');
    expect(api.savePushDevice).not.toHaveBeenCalled();
  });

  it('does nothing on start for an account that never turned them on', async () => {
    const app = iphoneApp({ permission: 'granted' });

    await syncPush(USER);
    await syncPush(null);

    expect(app.calls).toEqual([]);
  });
});

describe('turning notifications off in the iPhone app', () => {
  it('removes the device for the account and reads as off', async () => {
    iphoneApp({ permission: 'granted' }, ON);

    await disablePush(USER);

    expect(api.removePushDevice).toHaveBeenCalledWith(TOKEN);
    expect(await pushState(USER)).toBe('off');
  });

  it('removes the device on sign-out without registering or prompting', async () => {
    const app = iphoneApp({ permission: 'granted' }, ON);

    await forgetPushOnSignOut();

    expect(api.removePushDevice).toHaveBeenCalledWith(TOKEN);
    expect(app.calls).toEqual([]);
  });
});

describe('the app icon badge', () => {
  it('is set through the app, and cleared with zero', () => {
    const app = iphoneApp();

    setAppBadge(3);
    setAppBadge(0);

    expect(app.badges).toEqual([3, 0]);
  });
});

describe('a shell without the Push plugin (Android, an older iPhone build)', () => {
  it('cannot receive notifications, and nothing is asked of the server', async () => {
    vi.stubGlobal('window', {
      Capacitor: {
        isNativePlatform: () => true,
        getPlatform: () => 'android',
        PluginHeaders: [{ name: 'NativeAudio' }, { name: 'Widgets' }],
        nativePromise: vi.fn(),
        addListener: vi.fn()
      }
    });
    vi.stubGlobal('navigator', { userAgent: 'Android' });
    vi.stubGlobal('localStorage', makeStorage({ 'mh:push:user-1': 'on' }));

    expect(await pushState(USER)).toBe('unsupported');
    await syncPush(USER);
    await forgetPushOnSignOut();
    const stop = onPushOpened(vi.fn(), () => true);
    stop();

    expect(api.fetchPushConfig).not.toHaveBeenCalled();
    expect(api.removePushDevice).not.toHaveBeenCalled();
  });
});

describe('a tapped notification', () => {
  const anywhere = () => true;

  it('opens its in-app path, naming the account it was for', () => {
    expect(parseOpened({ url: '/chats/abc', userId: 'user-2' }, anywhere)).toBe(
      '/chats/abc?account=user-2'
    );
    expect(parseOpened({ url: '/library?artist=Daft%20Punk', userId: 'user-2' }, anywhere)).toBe(
      '/library?artist=Daft+Punk&account=user-2'
    );
    expect(parseOpened({ url: '/chats', userId: null }, anywhere)).toBe('/chats');
  });

  it.each([
    [{ url: null }],
    [{ url: 'https://evil.example/chats' }],
    [{ url: '//evil.example/chats' }],
    [{ url: '/\\evil.example' }],
    [{ url: 'javascript:alert(1)' }],
    [{ url: 42 }],
    [null]
  ])('goes nowhere for %j', (raw) => {
    expect(parseOpened(raw, anywhere)).toBeNull();
  });

  it('goes nowhere this account may not go', () => {
    const allowed = (pathname: string) => pathname.startsWith('/chats');

    expect(parseOpened({ url: '/settings/users' }, allowed)).toBeNull();
    expect(parseOpened({ url: '/chats/abc' }, allowed)).toBe('/chats/abc');
  });

  it('is followed when it started the app, and once', async () => {
    const app = iphoneApp({ opened: { url: '/chats/abc', userId: USER } });
    const open = vi.fn();

    onPushOpened(open, anywhere);
    await vi.waitFor(() => expect(open).toHaveBeenCalledWith('/chats/abc?account=user-1'));
    app.becomeVisible();
    app.nudge();
    await Promise.resolve();

    expect(open).toHaveBeenCalledTimes(1);
  });

  it('is followed in a running app on the nudge', async () => {
    const app = iphoneApp();
    const open = vi.fn();
    onPushOpened(open, anywhere);

    app.phone.opened = { url: '/chats/def' };
    app.nudge();

    await vi.waitFor(() => expect(open).toHaveBeenCalledWith('/chats/def'));
  });

  it('is left for the next listener once this one stopped', async () => {
    const app = iphoneApp();
    const open = vi.fn();
    const stop = onPushOpened(open, anywhere);
    await vi.waitFor(() => expect(app.calls).toContain('takeOpened'));
    stop();

    app.phone.opened = { url: '/chats/def' };
    app.nudge();
    await Promise.resolve();

    expect(open).not.toHaveBeenCalled();
    expect(app.phone.opened).toEqual({ url: '/chats/def' });
  });
});
