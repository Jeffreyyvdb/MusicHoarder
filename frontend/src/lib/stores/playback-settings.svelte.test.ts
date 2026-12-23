import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));

function createMemoryStorage(): Storage {
  const map = new Map<string, string>();
  return {
    get length() {
      return map.size;
    },
    clear() {
      map.clear();
    },
    getItem(key: string) {
      return map.get(key) ?? null;
    },
    key(index: number) {
      return [...map.keys()][index] ?? null;
    },
    removeItem(key: string) {
      map.delete(key);
    },
    setItem(key: string, value: string) {
      map.set(key, String(value));
    }
  };
}

describe('playbackSettingsStore', () => {
  let storage: Storage;

  beforeEach(async () => {
    vi.resetModules();
    storage = createMemoryStorage();
    vi.stubGlobal('window', { localStorage: storage });
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    playbackSettingsStore.resetForTest();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('starts with safe defaults (disabled, auto mode, prevent clipping on, -4.0 dB fallback)', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    expect(playbackSettingsStore.current).toEqual({
      enabled: false,
      mode: 'auto',
      preventClipping: true,
      untaggedPreampDb: -4.0
    });
  });

  it('persists changes to localStorage and reloads them accurately', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    playbackSettingsStore.setEnabled(true);
    playbackSettingsStore.setMode('album');
    playbackSettingsStore.setPreventClipping(false);
    playbackSettingsStore.setUntaggedPreampDb(-6.5);

    const stored = storage.getItem('musichoarder.playback.normalization.v1');
    expect(stored).not.toBeNull();

    playbackSettingsStore.setEnabled(false);
    storage.setItem(
      'musichoarder.playback.normalization.v1',
      JSON.stringify({
        enabled: true,
        mode: 'album',
        preventClipping: false,
        untaggedPreampDb: -6.5
      })
    );
    playbackSettingsStore.reloadFromStorage(storage);

    expect(playbackSettingsStore.current).toEqual({
      enabled: true,
      mode: 'album',
      preventClipping: false,
      untaggedPreampDb: -6.5
    });
  });

  it('steps fallback pre-amp in 0.5 dB increments, clamps bounds, and notifies subscribers', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const seen: number[] = [];
    const unsubscribe = playbackSettingsStore.subscribe((s) => seen.push(s.untaggedPreampDb));

    playbackSettingsStore.stepUntaggedPreamp(1);
    expect(playbackSettingsStore.untaggedPreampDb).toBe(-3.5);

    playbackSettingsStore.stepUntaggedPreamp(-1);
    expect(playbackSettingsStore.untaggedPreampDb).toBe(-4.0);

    playbackSettingsStore.setUntaggedPreampDb(40);
    expect(playbackSettingsStore.untaggedPreampDb).toBe(15.0);

    playbackSettingsStore.setUntaggedPreampDb(-40);
    expect(playbackSettingsStore.untaggedPreampDb).toBe(-15.0);

    expect(seen).toEqual([-3.5, -4.0, 15.0, -15.0]);
    unsubscribe();
  });
});
