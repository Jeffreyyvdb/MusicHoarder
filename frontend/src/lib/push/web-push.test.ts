import { beforeEach, describe, expect, it, vi } from 'vitest';

const fetchPushConfig = vi.fn();
const savePushSubscription = vi.fn();
const removePushSubscription = vi.fn();

vi.mock('#lib/api-client.ts', () => ({
  fetchPushConfig: (...args: unknown[]) => fetchPushConfig(...args),
  savePushSubscription: (...args: unknown[]) => savePushSubscription(...args),
  removePushSubscription: (...args: unknown[]) => removePushSubscription(...args)
}));

import {
  clearPushAskDismissed,
  disablePush,
  dismissPushAsk,
  enablePush,
  forgetPushOnSignOut,
  isPushAskDismissed
} from './web-push.ts';

function makeStorage(initial: Record<string, string> = {}) {
  const store = new Map(Object.entries(initial));
  return {
    getItem: (key: string) => store.get(key) ?? null,
    setItem: (key: string, value: string) => {
      store.set(key, value);
    },
    removeItem: (key: string) => {
      store.delete(key);
    },
    clear: () => {
      store.clear();
    },
    key: (i: number) => [...store.keys()][i] ?? null,
    get length() {
      return store.size;
    }
  };
}

describe('disablePush', () => {
  const prefKey = 'mh:push:user-1';

  beforeEach(() => {
    removePushSubscription.mockReset();
    vi.stubGlobal('window', { PushManager: function PushManager() {}, Notification: {} });
    vi.stubGlobal('Notification', { permission: 'granted' });
    vi.stubGlobal('localStorage', makeStorage({ [prefKey]: 'on' }));
    vi.stubGlobal('navigator', {
      serviceWorker: {
        ready: Promise.resolve({
          pushManager: {
            getSubscription: vi.fn().mockResolvedValue({ endpoint: 'https://push.example/sub-1' })
          }
        })
      }
    });
  });

  it('keeps local preference unchanged if removePushSubscription rejects', async () => {
    removePushSubscription.mockRejectedValueOnce(new Error('Server unreachable'));

    await expect(disablePush('user-1')).rejects.toThrow('Server unreachable');
    expect(removePushSubscription).toHaveBeenCalledWith('https://push.example/sub-1');
    expect(localStorage.getItem(prefKey)).toBe('on');
  });

  it('sets local preference to off only after removePushSubscription succeeds', async () => {
    removePushSubscription.mockResolvedValueOnce(undefined);

    await disablePush('user-1');
    expect(removePushSubscription).toHaveBeenCalledWith('https://push.example/sub-1');
    expect(localStorage.getItem(prefKey)).toBe('off');
  });

  it('lets sign-out go ahead when the server cannot be told', async () => {
    removePushSubscription.mockRejectedValueOnce(new Error('Server unreachable'));

    await expect(forgetPushOnSignOut()).resolves.toBeUndefined();
    expect(removePushSubscription).toHaveBeenCalledWith('https://push.example/sub-1');
  });
});

describe('push ask dismissal and enablePush', () => {
  const prefKey = 'mh:push:user-1';
  const dismissKey = 'mh:push-ask-dismissed';
  // Valid base64url string (4 bytes) for urlBase64ToBytes
  const publicKey = 'AQIDBA';

  beforeEach(() => {
    fetchPushConfig.mockReset();
    savePushSubscription.mockReset();
    removePushSubscription.mockReset();
    vi.stubGlobal('window', { PushManager: function PushManager() {}, Notification: {} });
    vi.stubGlobal('Notification', {
      permission: 'default',
      requestPermission: vi.fn().mockResolvedValue('granted')
    });
    vi.stubGlobal('localStorage', makeStorage({ [dismissKey]: 'user-1' }));
    vi.stubGlobal('navigator', {
      serviceWorker: {
        ready: Promise.resolve({
          pushManager: {
            getSubscription: vi.fn().mockResolvedValue(null),
            subscribe: vi.fn().mockResolvedValue({
              endpoint: 'https://push.example/sub-new',
              toJSON: () => ({ endpoint: 'https://push.example/sub-new' })
            })
          }
        })
      }
    });
  });

  it('tracks, dismisses, and clears dismissal per userId', () => {
    expect(isPushAskDismissed('user-1')).toBe(true);
    expect(isPushAskDismissed('user-2')).toBe(false);

    clearPushAskDismissed('user-2');
    expect(isPushAskDismissed('user-1')).toBe(true);

    clearPushAskDismissed('user-1');
    expect(isPushAskDismissed('user-1')).toBe(false);

    dismissPushAsk('user-2');
    expect(isPushAskDismissed('user-2')).toBe(true);
    expect(isPushAskDismissed('user-1')).toBe(false);
  });

  it('clears mh:push-ask-dismissed and writes pref on when enablePush succeeds', async () => {
    fetchPushConfig.mockResolvedValueOnce({ enabled: true, publicKey });
    savePushSubscription.mockResolvedValueOnce(undefined);

    const state = await enablePush('user-1');

    expect(state).toBe('on');
    expect(localStorage.getItem(prefKey)).toBe('on');
    expect(localStorage.getItem(dismissKey)).toBeNull();
    expect(isPushAskDismissed('user-1')).toBe(false);
    expect(savePushSubscription).toHaveBeenCalledWith(
      { endpoint: 'https://push.example/sub-new' },
      'user-1'
    );
  });

  it('does not write pref on or clear dismissal when permission is denied', async () => {
    vi.stubGlobal('Notification', {
      permission: 'default',
      requestPermission: vi.fn().mockResolvedValue('denied')
    });

    const state = await enablePush('user-1');

    expect(state).toBe('denied');
    expect(localStorage.getItem(prefKey)).toBeNull();
    expect(localStorage.getItem(dismissKey)).toBe('user-1');
    expect(fetchPushConfig).not.toHaveBeenCalled();
  });

  it('does not write pref on when server push is unavailable', async () => {
    fetchPushConfig.mockResolvedValueOnce({ enabled: false, publicKey: null });

    const state = await enablePush('user-1');

    expect(state).toBe('unavailable');
    expect(localStorage.getItem(prefKey)).toBeNull();
    expect(localStorage.getItem(dismissKey)).toBe('user-1');
  });
});
