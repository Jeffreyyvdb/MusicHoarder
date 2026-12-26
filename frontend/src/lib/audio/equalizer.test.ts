import { describe, expect, it } from 'vitest';
import {
  clampBandGainDb,
  computeEqualizerHeadroomDb,
  computeEqualizerHeadroomLinear,
  EQUALIZER_BANDS,
  EQUALIZER_FREQUENCIES,
  EQUALIZER_MAX_DB,
  EQUALIZER_MIN_DB,
  EQUALIZER_PRESET_BANDS,
  EQUALIZER_PRESETS,
  getPresetBands,
  isFlatEqualizer,
  normalizeEqualizerBands
} from './equalizer';

describe('equalizer model', () => {
  it('defines 10 ISO center frequencies with lowshelf, peaking, and highshelf filter types', () => {
    expect(EQUALIZER_FREQUENCIES).toEqual([31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000]);
    expect(EQUALIZER_BANDS).toHaveLength(10);
    expect(EQUALIZER_BANDS[0].filterType).toBe('lowshelf');
    for (let i = 1; i <= 8; i++) {
      expect(EQUALIZER_BANDS[i].filterType).toBe('peaking');
    }
    expect(EQUALIZER_BANDS[9].filterType).toBe('highshelf');
  });

  it('includes all required built-in presets plus Custom and loads valid 10-band curves', () => {
    expect(EQUALIZER_PRESETS.map((p) => p.label)).toEqual([
      'Flat',
      'Bass Boost',
      'Vocal',
      'Acoustic',
      'Electronic',
      'Rock',
      'Treble Boost',
      'Custom'
    ]);

    for (const [id, bands] of Object.entries(EQUALIZER_PRESET_BANDS)) {
      expect(bands, `preset ${id}`).toHaveLength(10);
      for (const gain of bands) {
        expect(gain).toBeGreaterThanOrEqual(EQUALIZER_MIN_DB);
        expect(gain).toBeLessThanOrEqual(EQUALIZER_MAX_DB);
      }
    }

    expect(getPresetBands('flat')).toEqual([0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    expect(isFlatEqualizer(getPresetBands('flat'))).toBe(true);
    expect(isFlatEqualizer(getPresetBands('bass-boost'))).toBe(false);
  });

  it('clamps band gains to [-12, +12] dB in 0.5 dB steps and handles invalid values', () => {
    expect(clampBandGainDb(18)).toBe(12);
    expect(clampBandGainDb(-25)).toBe(-12);
    expect(clampBandGainDb(3.26)).toBe(3.5);
    expect(clampBandGainDb(-3.24)).toBe(-3);
    expect(clampBandGainDb(-0)).toBe(0);
    expect(clampBandGainDb(Number.NaN)).toBe(0);
    expect(clampBandGainDb(Number.POSITIVE_INFINITY)).toBe(0);

    expect(normalizeEqualizerBands([20, -20, 3.5])).toEqual([12, -12, 3.5, 0, 0, 0, 0, 0, 0, 0]);
    expect(normalizeEqualizerBands(null)).toEqual([0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
  });

  it('computes automatic headroom attenuation only when enabled with positive boosts', () => {
    expect(computeEqualizerHeadroomDb([6, 4, 0, 0, 0, 0, 0, 0, 0, 0], false)).toBe(0);
    expect(computeEqualizerHeadroomLinear([6, 4, 0, 0, 0, 0, 0, 0, 0, 0], false)).toBe(1);

    expect(computeEqualizerHeadroomDb([-6, -3, 0, 0, 0, 0, 0, 0, 0, 0], true)).toBe(0);
    expect(computeEqualizerHeadroomLinear([-6, -3, 0, 0, 0, 0, 0, 0, 0, 0], true)).toBe(1);

    expect(computeEqualizerHeadroomDb([6, 4, -2, 0, 0, 0, 0, 0, 0, 0], true)).toBe(-6);
    expect(computeEqualizerHeadroomLinear([6, 4, -2, 0, 0, 0, 0, 0, 0, 0], true)).toBeCloseTo(
      10 ** (-6 / 20),
      5
    );
  });
});
