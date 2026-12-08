import { beforeEach, describe, expect, it, vi } from 'vitest';

function fakeStorage() {
  const items = new Map<string, string>();
  return {
    items,
    getItem: (key: string) => items.get(key) ?? null,
    setItem: (key: string, value: string) => void items.set(key, value)
  };
}

function fakeWindow(storage: ReturnType<typeof fakeStorage>) {
  const listeners = new Map<string, Set<(event: StorageEvent) => void>>();
  return {
    localStorage: storage,
    addEventListener: (type: string, listener: (event: StorageEvent) => void) => {
      let set = listeners.get(type);
      if (!set) {
        set = new Set();
        listeners.set(type, set);
      }
      set.add(listener);
    },
    dispatchStorage: (event: Partial<StorageEvent>) => {
      for (const listener of listeners.get('storage') ?? []) {
        listener(event as StorageEvent);
      }
    }
  };
}

let storage: ReturnType<typeof fakeStorage>;
let win: ReturnType<typeof fakeWindow>;

beforeEach(() => {
  vi.resetModules();
  storage = fakeStorage();
  win = fakeWindow(storage);
  vi.stubGlobal('window', win);
});

const load = async () => import('./shortcut-prefs.svelte.ts');

describe('shortcutPrefs', () => {
  it('defaults to enabled when localStorage has no entry', async () => {
    const { shortcutPrefs } = await load();
    expect(shortcutPrefs.enabled).toBe(true);
  });

  it('persists mh:character-shortcuts=0 when disabled and restores across reloads', async () => {
    const { shortcutPrefs, SHORTCUT_PREFS_STORAGE_KEY } = await load();
    shortcutPrefs.setEnabled(false);
    expect(shortcutPrefs.enabled).toBe(false);
    expect(storage.items.get(SHORTCUT_PREFS_STORAGE_KEY)).toBe('0');

    vi.resetModules();
    const { shortcutPrefs: reloaded } = await load();
    expect(reloaded.enabled).toBe(false);

    reloaded.setEnabled(true);
    expect(reloaded.enabled).toBe(true);
    expect(storage.items.get(SHORTCUT_PREFS_STORAGE_KEY)).toBe('1');
  });

  it('toggles between enabled and disabled', async () => {
    const { shortcutPrefs, SHORTCUT_PREFS_STORAGE_KEY } = await load();
    shortcutPrefs.toggle();
    expect(shortcutPrefs.enabled).toBe(false);
    expect(storage.items.get(SHORTCUT_PREFS_STORAGE_KEY)).toBe('0');

    shortcutPrefs.toggle();
    expect(shortcutPrefs.enabled).toBe(true);
    expect(storage.items.get(SHORTCUT_PREFS_STORAGE_KEY)).toBe('1');
  });

  it('syncs updates across open tabs via the storage event', async () => {
    const { shortcutPrefs, SHORTCUT_PREFS_STORAGE_KEY } = await load();
    expect(shortcutPrefs.enabled).toBe(true);

    win.dispatchStorage({ key: SHORTCUT_PREFS_STORAGE_KEY, newValue: '0' });
    expect(shortcutPrefs.enabled).toBe(false);

    // Unrelated keys do not change the preference.
    win.dispatchStorage({ key: 'mh:other', newValue: '1' });
    expect(shortcutPrefs.enabled).toBe(false);

    win.dispatchStorage({ key: SHORTCUT_PREFS_STORAGE_KEY, newValue: '1' });
    expect(shortcutPrefs.enabled).toBe(true);

    // Clearing localStorage resets to the default (enabled).
    win.dispatchStorage({ key: SHORTCUT_PREFS_STORAGE_KEY, newValue: '0' });
    expect(shortcutPrefs.enabled).toBe(false);
    storage.items.clear();
    win.dispatchStorage({ key: null, newValue: null });
    expect(shortcutPrefs.enabled).toBe(true);
  });

  it('defaults to enabled during SSR when window is undefined', async () => {
    vi.stubGlobal('window', undefined);
    const { shortcutPrefs } = await load();
    expect(shortcutPrefs.enabled).toBe(true);
    shortcutPrefs.setEnabled(false);
    expect(shortcutPrefs.enabled).toBe(false);
  });

  it('falls back gracefully when localStorage throws', async () => {
    vi.stubGlobal('window', {
      localStorage: {
        getItem: () => {
          throw new Error('SecurityError');
        },
        setItem: () => {
          throw new Error('QuotaExceededError');
        }
      }
    });
    const { shortcutPrefs } = await load();
    expect(shortcutPrefs.enabled).toBe(true);
    shortcutPrefs.setEnabled(false);
    expect(shortcutPrefs.enabled).toBe(false);
  });
});
