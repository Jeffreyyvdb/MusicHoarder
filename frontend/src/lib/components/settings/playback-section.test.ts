import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { EQUALIZER_PRESETS } from '#lib/audio/equalizer.ts';
import { resolveSegmentedKeyTarget } from '#lib/components/ui/segmented-control/ids.ts';

vi.mock('$app/env', () => ({
  browser: false
}));

vi.mock('#lib/native/native-audio.ts', () => ({
  equalizerAvailable: () => true,
  transitionsAvailable: () => true
}));

import PlaybackSection from '#lib/components/settings/PlaybackSection.svelte';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { playbackSettingsStore } from '#lib/stores/playback-settings.svelte.ts';

const PLAYBACK_SECTION_PATH = resolve(import.meta.dirname, 'PlaybackSection.svelte');

function extractPresetRadios(html: string): string[] {
  const groupStart = html.indexOf('aria-labelledby="equalizer-preset-label"');
  expect(groupStart, 'equalizer preset radiogroup should be rendered').toBeGreaterThanOrEqual(0);
  const groupEnd = html.indexOf('</div>', groupStart);
  const groupHtml = html.slice(groupStart, groupEnd);
  return [...groupHtml.matchAll(/<button\b[^>]*>/g)].map((match) => match[0]);
}

beforeEach(() => {
  playbackSettingsStore.resetForTest();
  liveAnnouncer.reset();
});

describe('PlaybackSection accessibility and reflow', () => {
  it('uses focus-ring instead of focus-visible:outline-none on Reset to Flat and preset radios', () => {
    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerPreset('bass-boost');

    const { body } = render(PlaybackSection);

    expect(body).not.toContain('focus-visible:outline-none');

    const resetButtonMatch = body.match(/<button\b[^>]*>(?:(?!<\/button>)[\s\S])*?Reset to Flat/);
    expect(resetButtonMatch, 'Reset to Flat button should be rendered').not.toBeNull();
    expect(resetButtonMatch![0]).toContain('focus-ring');

    const radios = extractPresetRadios(body);
    expect(radios).toHaveLength(7);
    for (const radio of radios) {
      expect(radio).toContain('role="radio"');
      expect(radio).toContain('focus-ring');
    }
  });

  it('sets roving tabindex on equalizer preset radios across built-in and custom presets', () => {
    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerPreset('vocal');

    const vocalHtml = render(PlaybackSection).body;
    const vocalRadios = extractPresetRadios(vocalHtml);
    expect(vocalRadios).toHaveLength(7);
    vocalRadios.forEach((radio, index) => {
      const isVocal = index === 2;
      expect(radio).toContain(`aria-checked="${isVocal}"`);
      expect(radio).toContain(`tabindex="${isVocal ? 0 : -1}"`);
    });

    playbackSettingsStore.setEqualizerBand(0, 4.5);
    const customHtml = render(PlaybackSection).body;
    const customRadios = extractPresetRadios(customHtml);
    expect(customRadios).toHaveLength(8);
    customRadios.forEach((radio, index) => {
      const isCustom = index === 7;
      expect(radio).toContain(`aria-checked="${isCustom}"`);
      expect(radio).toContain(`tabindex="${isCustom ? 0 : -1}"`);
    });
  });

  it('uses a scrollable 44px touch strip on mobile and a 10-column desktop grid with vertical dB axis', () => {
    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerBand(0, -11.5);

    const { body } = render(PlaybackSection);

    expect(body).toContain('overflow-x-auto overflow-y-hidden');
    expect(body).toContain('sm:grid sm:grid-cols-10');
    expect(body).not.toContain('grid-cols-10 gap-0.5');
    expect(body).toContain('data-testid="eq-db-axis"');
    expect(body).toContain('data-testid="eq-zero-line"');
    expect(body).toContain('data-testid="eq-band-value-31"');
    expect(body).toContain('touch-none');
  });

  it('resolves Arrow, Home, and End navigation for built-in and custom equalizer presets', () => {
    const builtInItems = EQUALIZER_PRESETS.filter((p) => p.id !== 'custom').map((p) => ({
      value: p.id
    }));
    const withCustomItems = EQUALIZER_PRESETS.map((p) => ({ value: p.id }));

    expect(resolveSegmentedKeyTarget('ArrowRight', 0, builtInItems, false)).toBe(1);
    expect(resolveSegmentedKeyTarget('ArrowDown', 1, builtInItems, false)).toBe(2);
    expect(resolveSegmentedKeyTarget('ArrowLeft', 0, builtInItems, false)).toBe(6);
    expect(resolveSegmentedKeyTarget('ArrowUp', 0, builtInItems, false)).toBe(6);
    expect(resolveSegmentedKeyTarget('Home', 4, builtInItems, false)).toBe(0);
    expect(resolveSegmentedKeyTarget('End', 0, builtInItems, false)).toBe(6);

    expect(resolveSegmentedKeyTarget('ArrowRight', 7, withCustomItems, false)).toBe(0);
    expect(resolveSegmentedKeyTarget('ArrowLeft', 7, withCustomItems, false)).toBe(6);
    expect(resolveSegmentedKeyTarget('End', 0, withCustomItems, false)).toBe(7);

    for (const key of ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End']) {
      expect(resolveSegmentedKeyTarget(key, 0, builtInItems, true)).toBe(-1);
    }
  });

  it('wires focus handoff and live status announcements for Reset to Flat and stepper boundaries', () => {
    const source = readFileSync(PLAYBACK_SECTION_PATH, 'utf8');

    expect(source).not.toContain('focus-visible:outline-none');
    expect(source).toContain('resolveSegmentedKeyTarget');
    expect(source).toContain('captureFocusHandoff(resetEqualizerBtn)');
    expect(source).toContain("liveAnnouncer.announce('Equalizer reset to Flat')");
    expect(source).toContain('handleStepCrossfade(-1)');
    expect(source).toContain('handleStepCrossfade(1)');
    expect(source).toContain('handleStepPreamp(-1)');
    expect(source).toContain('handleStepPreamp(1)');
    expect(source).toContain('captureFocusHandoff(activeBtn)');
    expect(source).toContain('handoff.moveAfterTick([() => oppositeBtn])');
  });
});
