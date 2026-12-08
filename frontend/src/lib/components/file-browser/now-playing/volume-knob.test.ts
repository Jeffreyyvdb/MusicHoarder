import { describe, expect, it } from 'vitest';
import {
  isKnobClick,
  KNOB_CLICK_THRESHOLD_PX,
  knobAngleToVolume,
  stepVolumeLevel,
  VOLUME_STEP
} from './volume-knob.ts';

const RECT = { left: 100, top: 200, width: 72, height: 72 }; // center: (136, 236)

describe('knobAngleToVolume', () => {
  it('maps 12 o’clock to 50%', () => {
    expect(knobAngleToVolume(RECT, 136, 200)).toBeCloseTo(0.5, 5);
  });

  it('maps -135° (7:30) to 0% and +135° (4:30) to 100%', () => {
    expect(knobAngleToVolume(RECT, 136 - 20, 236 + 20)).toBeCloseTo(0, 5);
    expect(knobAngleToVolume(RECT, 136 + 20, 236 + 20)).toBeCloseTo(1, 5);
  });

  it('maps 9 o’clock (-90°) and 3 o’clock (+90°) proportionally across the 270° sweep', () => {
    expect(knobAngleToVolume(RECT, 100, 236)).toBeCloseTo(45 / 270, 5);
    expect(knobAngleToVolume(RECT, 172, 236)).toBeCloseTo(225 / 270, 5);
  });

  it('clamps clicks in the bottom dead zone to 0% on the left and 100% on the right', () => {
    expect(knobAngleToVolume(RECT, 136 - 4, 236 + 30)).toBe(0);
    expect(knobAngleToVolume(RECT, 136 + 4, 236 + 30)).toBe(1);
  });

  it('returns null for dead-center clicks or empty rects', () => {
    expect(knobAngleToVolume(RECT, 136, 236)).toBeNull();
    expect(knobAngleToVolume({ left: 0, top: 0, width: 0, height: 72 }, 10, 10)).toBeNull();
  });
});

describe('isKnobClick', () => {
  it('treats movement under 4px as a click and >= 4px as a drag', () => {
    expect(isKnobClick(10, 20, 10, 20)).toBe(true);
    expect(isKnobClick(10, 20, 12, 22)).toBe(true); // ~2.83px
    expect(isKnobClick(10, 20, 10, 20 + KNOB_CLICK_THRESHOLD_PX)).toBe(false);
    expect(isKnobClick(10, 20, 13, 23)).toBe(false); // ~4.24px
  });
});

describe('stepVolumeLevel', () => {
  it('steps cleanly by 5% and clamps within [0, 1]', () => {
    expect(stepVolumeLevel(0.1, VOLUME_STEP)).toBe(0.15);
    expect(stepVolumeLevel(0.3, -VOLUME_STEP)).toBe(0.25);
    expect(stepVolumeLevel(0.98, VOLUME_STEP)).toBe(1);
    expect(stepVolumeLevel(0.02, -VOLUME_STEP)).toBe(0);
  });
});
