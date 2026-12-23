import { describe, expect, it } from 'vitest';
import {
  formatSpeedLabel,
  formatSpeedTriggerAriaLabel,
  PLAYBACK_SPEED_OPTIONS
} from './playback-speed.ts';

describe('playback-speed', () => {
  it('exposes the expected sorted presets including 1× normal speed', () => {
    expect(PLAYBACK_SPEED_OPTIONS).toEqual([0.5, 0.65, 0.75, 0.85, 1, 1.1, 1.25, 1.5]);
  });

  it('formats 1 as Normal and other rates with a multiplication sign', () => {
    expect(formatSpeedLabel(1)).toBe('Normal');
    expect(formatSpeedLabel(0.5)).toBe('0.5×');
    expect(formatSpeedLabel(0.85)).toBe('0.85×');
    expect(formatSpeedLabel(1.25)).toBe('1.25×');
    expect(formatSpeedLabel(1.5)).toBe('1.5×');
  });

  it('starts trigger aria-labels with the visible {rate}× label for every preset', () => {
    expect(formatSpeedTriggerAriaLabel(1)).toBe('1× (Normal), Playback speed');
    expect(formatSpeedTriggerAriaLabel(0.5)).toBe('0.5×, Playback speed');
    expect(formatSpeedTriggerAriaLabel(1.25)).toBe('1.25×, Playback speed');
    expect(formatSpeedTriggerAriaLabel(1.5)).toBe('1.5×, Playback speed');

    for (const rate of PLAYBACK_SPEED_OPTIONS) {
      expect(formatSpeedTriggerAriaLabel(rate).startsWith(`${rate}×`)).toBe(true);
    }
  });
});
