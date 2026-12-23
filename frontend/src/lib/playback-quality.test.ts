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

  it('renders Cellular streaming bitrates, Wi-Fi quality, skip-smaller switch, and network override', () => {
    const { body } = render(PlaybackSection);
    expect(body).toContain('Cellular streaming');
    expect(body).toContain('Original');
    expect(body).toContain('320 kbps');
    expect(body).toContain('256 kbps');
    expect(body).toContain('192 kbps');
    expect(body).toContain('Recommended');
    expect(body).toContain('128 kbps');
    expect(body).toContain('Lowest data use');
    expect(body).toContain('Wi-Fi streaming');
    expect(body).toContain('Wi-Fi quality');
    expect(body).toContain('Skip transcoding for smaller files');
    expect(body).toContain('Use cellular quality on this device');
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

  it('disables dependent loudness controls when normalization is off and enables them when on', () => {
    const disabledRender = render(PlaybackSection).body;
    expect(disabledRender).toMatch(
      /role="radiogroup"[^>]*aria-labelledby="normalization-mode-label"[^>]*aria-disabled="true"/
    );
    expect(disabledRender).toMatch(/role="radio"[^>]*\sdisabled=""[^>]*>\s*Auto\s*<\/button>/);
    expect(disabledRender).toMatch(/role="radio"[^>]*\sdisabled=""[^>]*>\s*Track\s*<\/button>/);
    expect(disabledRender).toMatch(/role="radio"[^>]*\sdisabled=""[^>]*>\s*Album\s*<\/button>/);
    expect(disabledRender).toMatch(
      /<button[^>]*aria-label="Prevent clipping"[^>]*\sdisabled=""[^>]*>/
    );
    expect(disabledRender).toMatch(
      /<button[^>]*aria-label="Decrease fallback pre-amp"[^>]*\sdisabled=""[^>]*>/
    );
    expect(disabledRender).toMatch(
      /<button[^>]*aria-label="Increase fallback pre-amp"[^>]*\sdisabled=""[^>]*>/
    );
    expect(disabledRender).toContain('-4.0 dB');

    playbackSettingsStore.setEnabled(true);
    const enabledRender = render(PlaybackSection).body;
    expect(enabledRender).not.toMatch(
      /role="radiogroup"[^>]*aria-labelledby="normalization-mode-label"[^>]*aria-disabled="true"/
    );
    expect(enabledRender).not.toMatch(/role="radio"[^>]*\sdisabled=""[^>]*>\s*Auto\s*<\/button>/);
    expect(enabledRender).not.toMatch(/role="radio"[^>]*\sdisabled=""[^>]*>\s*Track\s*<\/button>/);
    expect(enabledRender).not.toMatch(/role="radio"[^>]*\sdisabled=""[^>]*>\s*Album\s*<\/button>/);
    expect(enabledRender).not.toMatch(
      /<button[^>]*aria-label="Prevent clipping"[^>]*\sdisabled=""[^>]*>/
    );
    expect(enabledRender).not.toMatch(
      /<button[^>]*aria-label="Decrease fallback pre-amp"[^>]*\sdisabled=""[^>]*>/
    );
    expect(enabledRender).not.toMatch(
      /<button[^>]*aria-label="Increase fallback pre-amp"[^>]*\sdisabled=""[^>]*>/
    );
  });
});

describe('StreamingQualitySection SSR', () => {
  beforeEach(() => {
    playbackQualityStore.resetForTest();
  });

  it('places Skip transcoding for smaller files in a standalone Transcoding section with a sublabel and updated cellular footer', () => {
    const { body } = render(StreamingQualitySection);

    expect(body).toContain(
      'Automatically compresses lossless and higher-bitrate tracks using AAC on Apple devices and Safari, or Opus on Android and other browsers. Transcoded streams are cached on your server for fast seeking.'
    );
    expect(body).toMatch(/<h2\b[^>]*>[^]*?Transcoding[^]*?<\/h2>/);
    expect(body).toContain('Skip transcoding for smaller files');
    expect(body).toContain(
      'Stream lossy tracks at or below the target bitrate without transcoding on both Wi-Fi and cellular'
    );
    expect(body).not.toContain(
      'Inactive while both cellular and Wi-Fi quality are set to Original.'
    );

    const wifiSectionIndex = body.indexOf('Wi-Fi streaming');
    const transcodingSectionIndex = body.indexOf('Transcoding');
    const skipSwitchIndex = body.indexOf('Skip transcoding for smaller files');
    expect(wifiSectionIndex).toBeGreaterThan(-1);
    expect(transcodingSectionIndex).toBeGreaterThan(wifiSectionIndex);
    expect(skipSwitchIndex).toBeGreaterThan(transcodingSectionIndex);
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
