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

class MemoryStorage {
  values = new Map<string, string>();
  getItem(key: string) {
    return this.values.get(key) ?? null;
  }
  setItem(key: string, value: string) {
    this.values.set(key, value);
  }
}

describe('playback-quality helpers', () => {
  it('round-trips valid preferences and ignores invalid stored values', () => {
    const storage = new MemoryStorage() as unknown as Storage;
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

  it('renders SegmentedControl radiogroup with labelledBy, roving tabindex, and focus-ring', () => {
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
    expect(radios[0]).toContain('aria-checked="false"');
    expect(radios[0]).toContain('tabindex="-1"');
    expect(radios[1]).toContain('aria-checked="true"');
    expect(radios[1]).toContain('tabindex="0"');
    expect(radios[2]).toContain('aria-checked="false"');
    expect(radios[2]).toContain('tabindex="-1"');

    for (const radio of radios) {
      expect(radio).toContain('focus-ring');
      expect(radio).not.toContain('focus-visible:outline-none');
      expect(radio).not.toContain('focus-visible:outline-hidden');
    }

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
    for (const radio of radios) {
      expect(radio).toMatch(/\bdisabled(?:="")?\b/);
    }
    expect(body).toMatch(/aria-label="Decrease fallback pre-amp"[^>]*\bdisabled(?:="")?\b/);
    expect(body).toMatch(/aria-label="Increase fallback pre-amp"[^>]*\bdisabled(?:="")?\b/);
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
