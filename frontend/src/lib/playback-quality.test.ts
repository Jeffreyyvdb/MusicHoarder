import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';

vi.mock('$app/env', () => ({ browser: false }));

import {
  classifyBrowserConnection,
  classifyCapacitorConnection,
  DEFAULT_PLAYBACK_QUALITY_PREFS,
  isCellularActive,
  PLAYBACK_QUALITY_STORAGE_KEY,
  readPlaybackQualityPrefs,
  resolveActiveQuality,
  writePlaybackQualityPrefs
} from '#lib/playback-quality.ts';
import PlaybackSection from '#lib/components/settings/PlaybackSection.svelte';
import StreamingQualitySection from '#lib/components/settings/StreamingQualitySection.svelte';
import { playbackQualityStore } from '#lib/stores/playback-quality.svelte.ts';
import { playbackSettingsStore } from '#lib/stores/playback-settings.svelte.ts';
import { memoryStorage } from '#lib/testing/memory-storage.ts';

describe('playback-quality helpers', () => {
  it('round-trips valid preferences and ignores invalid stored values', () => {
    const storage = memoryStorage() as unknown as Storage;
    expect(readPlaybackQualityPrefs(storage)).toEqual(DEFAULT_PLAYBACK_QUALITY_PREFS);

    writePlaybackQualityPrefs(storage, {
      cellularQuality: 128,
      wifiQuality: 320,
      skipSmallerFiles: false,
      cellularOverride: true
    });
    expect(readPlaybackQualityPrefs(storage)).toEqual({
      cellularQuality: 128,
      wifiQuality: 320,
      skipSmallerFiles: false,
      cellularOverride: true
    });

    storage.setItem(
      PLAYBACK_QUALITY_STORAGE_KEY,
      JSON.stringify({ cellularQuality: 999, wifiQuality: 'bogus', skipSmallerFiles: 'yes' })
    );
    expect(readPlaybackQualityPrefs(storage)).toEqual(DEFAULT_PLAYBACK_QUALITY_PREFS);
  });

  it('classifies Capacitor and browser network connections', () => {
    expect(classifyCapacitorConnection('cellular')).toBe('cellular');
    expect(classifyCapacitorConnection('wifi')).toBe('wifi');
    expect(classifyCapacitorConnection('none')).toBe('unknown');

    expect(classifyBrowserConnection({ type: 'cellular' })).toBe('cellular');
    expect(classifyBrowserConnection({ type: 'wifi' })).toBe('wifi');
    expect(classifyBrowserConnection({ saveData: true })).toBe('cellular');
    expect(classifyBrowserConnection(undefined)).toBe('unknown');
  });

  it('resolves active quality for Wi-Fi, cellular, and manual override', () => {
    const prefs = {
      cellularQuality: 192 as const,
      wifiQuality: 'original' as const,
      skipSmallerFiles: true,
      cellularOverride: false
    };
    expect(resolveActiveQuality(prefs, 'wifi')).toBe('original');
    expect(resolveActiveQuality(prefs, 'cellular')).toBe(192);
    expect(resolveActiveQuality(prefs, 'unknown')).toBe('original');
    expect(isCellularActive('unknown', true)).toBe(true);
    expect(resolveActiveQuality({ ...prefs, cellularOverride: true }, 'unknown')).toBe(192);
  });
});

describe('PlaybackSection SSR', () => {
  beforeEach(() => {
    playbackQualityStore.resetForTest();
    playbackSettingsStore.resetForTest();
  });

  it('notifies subscribers when switching between Wi-Fi and cellular', () => {
    const listener = vi.fn();
    const unsub = playbackQualityStore.subscribe(listener);
    playbackQualityStore.setDetectedNetwork('cellular');
    expect(playbackQualityStore.activeQuality).toBe(192);
    expect(listener).toHaveBeenCalledTimes(1);

    playbackQualityStore.setDetectedNetwork('wifi');
    expect(playbackQualityStore.activeQuality).toBe('original');
    expect(listener).toHaveBeenCalledTimes(2);
    unsub();
  });

  it('renders crossfade duration and disables album-gapless toggle while crossfade is off', () => {
    const { body: offBody } = render(PlaybackSection);
    expect(offBody).toContain('Transitions');
    expect(offBody).toContain('Crossfade');
    expect(offBody).toContain('Keep album tracks gapless');
    expect(offBody).toContain('Off');
    expect(offBody).toMatch(/aria-label="Keep album tracks gapless"[^>]*disabled/);

    playbackSettingsStore.setCrossfadeSeconds(5);
    const { body: onBody } = render(PlaybackSection);
    expect(onBody).toContain('5s');
    expect(onBody).not.toMatch(/aria-label="Keep album tracks gapless"[^>]*disabled/);
  });

  it('renders SegmentedControl radiogroup with labelledBy and focus-ring', () => {
    playbackSettingsStore.setEnabled(true);
    playbackSettingsStore.setMode('track');

    const { body } = render(PlaybackSection);

    const segmentedHtml = body.match(
      /<div\b[^>]*data-slot="segmented-control"[^>]*>[\s\S]*?<\/div>/
    )?.[0];
    expect(segmentedHtml).toBeDefined();
    expect(segmentedHtml).toContain('role="radiogroup"');
    expect(segmentedHtml).toContain('aria-labelledby="normalization-mode-label"');
    expect(segmentedHtml).not.toContain('aria-label=');

    const radios = [...(segmentedHtml ?? '').matchAll(/<button\b[^>]*role="radio"[^>]*>/g)].map(
      (m) => m[0]
    );
    expect(radios).toHaveLength(3);
    expect(radios.map((r) => r.includes('aria-checked="true"'))).toEqual([false, true, false]);

    const decreaseBtn = body.match(
      /<button\b[^>]*aria-label="Decrease fallback pre-amp"[^>]*>/
    )?.[0];
    const increaseBtn = body.match(
      /<button\b[^>]*aria-label="Increase fallback pre-amp"[^>]*>/
    )?.[0];
    expect(decreaseBtn).toContain('focus-ring');
    expect(decreaseBtn).not.toContain('focus-visible:outline-none');
    expect(decreaseBtn).not.toContain('focus-visible:outline-hidden');
    expect(increaseBtn).toContain('focus-ring');
    expect(increaseBtn).not.toContain('focus-visible:outline-none');
    expect(increaseBtn).not.toContain('focus-visible:outline-hidden');

    expect(body).toContain('data-testid="fallback-preamp-value"');
    expect(body).toContain('aria-live="polite"');
  });

  it('disables the normalization radiogroup and all radio buttons when loudness normalization is off', () => {
    playbackSettingsStore.setEnabled(false);

    const { body } = render(PlaybackSection);

    const segmentedHtml = body.match(
      /<div\b[^>]*data-slot="segmented-control"[^>]*>[\s\S]*?<\/div>/
    )?.[0];
    expect(segmentedHtml).toBeDefined();
    expect(segmentedHtml).toContain('role="radiogroup"');
    expect(segmentedHtml).toContain('aria-labelledby="normalization-mode-label"');
    expect(segmentedHtml).toContain('aria-disabled="true"');

    const radios = [...(segmentedHtml ?? '').matchAll(/<button\b[^>]*role="radio"[^>]*>/g)].map(
      (m) => m[0]
    );
    expect(radios).toHaveLength(3);
    expect(body).toMatch(/aria-label="Decrease fallback pre-amp"[^>]*\bdisabled(?:="")?\b/);
    expect(body).toMatch(/aria-label="Increase fallback pre-amp"[^>]*\bdisabled(?:="")?\b/);
  });

  it('renders vertical dB axis rail, 0 dB reference line, touch-none 44px sliders, Custom chip, and Undo button', () => {
    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerBand(0, 4);
    playbackSettingsStore.setEqualizerPreset('vocal');

    const { body } = render(PlaybackSection);

    // Vertical dB axis rail and 0 dB center guide line
    expect(body).toContain('data-testid="eq-db-axis"');
    expect(body).toContain('+12 dB');
    expect(body).toContain('0 dB');
    expect(body).toContain('-12 dB');
    expect(body).toContain('data-testid="eq-zero-line"');

    // Every equalizer range input includes touch-none and 44px (w-11) width for touch viewports
    const rangeInputs = [...body.matchAll(/<input\b[^>]*type="range"[^>]*>/g)].map((m) => m[0]);
    expect(rangeInputs).toHaveLength(10);
    for (const input of rangeInputs) {
      expect(input).toContain('touch-none');
      expect(input).toContain('w-11');
      expect(input).toContain('aria-label=');
      expect(input).toContain('aria-valuetext=');
    }

    // Custom chip remains visible while Vocal is active because a non-flat custom curve exists
    expect(body).toContain('>Custom</button>');
    expect(body).not.toContain('>Undo</button>');

    // Resetting reveals inline Undo action
    playbackSettingsStore.resetEqualizer();
    const { body: resetBody } = render(PlaybackSection);
    expect(resetBody).toContain('>Undo</button>');
    expect(resetBody).toContain('>Custom</button>');
  });
});

describe('StreamingQualitySection SSR', () => {
  beforeEach(() => {
    playbackQualityStore.resetForTest();
  });

  it('disables the skip-transcoding switch and explains why when both cellular and Wi-Fi quality are Original', () => {
    playbackQualityStore.setCellularQuality('original');
    playbackQualityStore.setWifiQuality('original');

    const { body } = render(StreamingQualitySection);
    expect(body).toContain('Inactive while both cellular and Wi-Fi quality are set to Original.');
    expect(body).toMatch(/aria-label="Skip transcoding for smaller files"[^>]*disabled/);

    playbackQualityStore.setWifiQuality(256);
    const { body: wifiCappedBody } = render(StreamingQualitySection);
    expect(wifiCappedBody).not.toContain(
      'Inactive while both cellular and Wi-Fi quality are set to Original.'
    );
    expect(wifiCappedBody).not.toMatch(
      /aria-label="Skip transcoding for smaller files"[^>]*disabled/
    );
  });
});
