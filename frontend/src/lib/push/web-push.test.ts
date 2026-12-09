import { beforeEach, describe, expect, it, vi } from 'vitest';

const removePushSubscription = vi.fn();

vi.mock('#lib/api-client.ts', () => ({
  fetchPushConfig: vi.fn(),
  savePushSubscription: vi.fn(),
  removePushSubscription: (...args: unknown[]) => removePushSubscription(...args)
}));

import { disablePush, forgetPushOnSignOut } from './web-push.ts';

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
