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

  it('persists crossfade duration and album-gapless settings and clamps bounds', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    let notifications = 0;
    const unsubscribe = playbackSettingsStore.subscribe(() => {
      notifications += 1;
    });

    expect(playbackSettingsStore.transitions).toEqual({
      crossfadeSeconds: 0,
      preserveAlbumGapless: true
    });

    playbackSettingsStore.stepCrossfadeSeconds(1);
    expect(playbackSettingsStore.crossfadeSeconds).toBe(1);

    playbackSettingsStore.setCrossfadeSeconds(25);
    expect(playbackSettingsStore.crossfadeSeconds).toBe(12);

    playbackSettingsStore.setCrossfadeSeconds(-3);
    expect(playbackSettingsStore.crossfadeSeconds).toBe(0);

    playbackSettingsStore.setCrossfadeSeconds(5);
    playbackSettingsStore.setPreserveAlbumGapless(false);
    expect(notifications).toBe(5);

    const stored = storage.getItem('musichoarder.playback.transitions.v1');
    expect(stored).not.toBeNull();

    playbackSettingsStore.setCrossfadeSeconds(0);
    playbackSettingsStore.setPreserveAlbumGapless(true);
    storage.setItem(
      'musichoarder.playback.transitions.v1',
      JSON.stringify({ crossfadeSeconds: 5, preserveAlbumGapless: false })
    );
    playbackSettingsStore.reloadFromStorage(storage);

    expect(playbackSettingsStore.transitions).toEqual({
      crossfadeSeconds: 5,
      preserveAlbumGapless: false
    });
    unsubscribe();
  });

  it('persists equalizer settings, loads presets, switches to custom on band drag, clamps bounds, and resets to flat', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const seen: Array<{ enabled: boolean; preset: string; band0: number }> = [];
    const unsubscribe = playbackSettingsStore.subscribeEqualizer((eq) =>
      seen.push({ enabled: eq.enabled, preset: eq.preset, band0: eq.bands[0] })
    );

    expect(playbackSettingsStore.equalizer).toEqual({
      enabled: false,
      preset: 'flat',
      bands: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
    });

    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerPreset('bass-boost');
    expect(playbackSettingsStore.equalizerPreset).toBe('bass-boost');
    expect(playbackSettingsStore.equalizerBands).toEqual([6, 5, 4, 2, 0, 0, 0, 0, 0, 0]);

    // Dragging a band switches preset to custom and clamps to [-12, +12] dB
    playbackSettingsStore.setEqualizerBand(0, 18);
    expect(playbackSettingsStore.equalizerPreset).toBe('custom');
    expect(playbackSettingsStore.equalizerBands[0]).toBe(12);

    playbackSettingsStore.setEqualizerBand(9, -20);
    expect(playbackSettingsStore.equalizerBands[9]).toBe(-12);

    // Verify localStorage persistence and reload
    const stored = storage.getItem('musichoarder.playback.equalizer.v1');
    expect(stored).not.toBeNull();

    playbackSettingsStore.resetEqualizer();
    expect(playbackSettingsStore.equalizerPreset).toBe('flat');
    expect(playbackSettingsStore.equalizerBands).toEqual([0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);

    storage.setItem('musichoarder.playback.equalizer.v1', stored!);
    playbackSettingsStore.reloadFromStorage(storage);
    expect(playbackSettingsStore.equalizer).toEqual({
      enabled: true,
      preset: 'custom',
      bands: [12, 5, 4, 2, 0, 0, 0, 0, 0, -12]
    });

    expect(seen).toEqual([
      { enabled: true, preset: 'flat', band0: 0 },
      { enabled: true, preset: 'bass-boost', band0: 6 },
      { enabled: true, preset: 'custom', band0: 12 },
      { enabled: true, preset: 'custom', band0: 12 },
      { enabled: true, preset: 'flat', band0: 0 }
    ]);
    unsubscribe();
  });
});
