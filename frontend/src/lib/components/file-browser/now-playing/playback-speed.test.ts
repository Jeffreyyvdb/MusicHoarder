import { describe, expect, it } from 'vitest';
import { formatSpeedTriggerAriaLabel } from './playback-speed.ts';

describe('playback-speed', () => {
  it('starts trigger aria-labels with the visible {rate}× label for a speed', () => {
    expect(formatSpeedTriggerAriaLabel(1)).toBe('1× (Normal), Playback speed');
    expect(formatSpeedTriggerAriaLabel(0.5)).toBe('0.5×, Playback speed');
    expect(formatSpeedTriggerAriaLabel(1.25)).toBe('1.25×, Playback speed');
    expect(formatSpeedTriggerAriaLabel(1.5)).toBe('1.5×, Playback speed');
  });
});
