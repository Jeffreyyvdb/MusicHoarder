import { describe, expect, it } from 'vitest';
import {
  clampBandGainDb,
  computeBiquadCoefficients,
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
  normalizeEqualizerBands,
  UNITY_BIQUAD
} from './equalizer';

function biquadMagnitudeAt(
  coeffs: { b0: number; b1: number; b2: number; a1: number; a2: number },
  freqHz: number,
  sampleRateHz: number
): number {
  const w = (2 * Math.PI * freqHz) / sampleRateHz;
  const cos1 = Math.cos(w);
  const sin1 = Math.sin(w);
  const cos2 = Math.cos(2 * w);
  const sin2 = Math.sin(2 * w);

  const numRe = coeffs.b0 + coeffs.b1 * cos1 + coeffs.b2 * cos2;
  const numIm = -(coeffs.b1 * sin1 + coeffs.b2 * sin2);
  const denRe = 1 + coeffs.a1 * cos1 + coeffs.a2 * cos2;
  const denIm = -(coeffs.a1 * sin1 + coeffs.a2 * sin2);

  return Math.hypot(numRe, numIm) / Math.hypot(denRe, denIm);
}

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

  it('computes accurate Audio EQ Cookbook biquad coefficients and bypasses when gain is 0 dB or invalid', () => {
    expect(computeBiquadCoefficients('peaking', 1000, 48000, 0)).toEqual(UNITY_BIQUAD);
    expect(computeBiquadCoefficients('highshelf', 25000, 48000, 6)).toEqual(UNITY_BIQUAD);

    // Peaking filter at 1 kHz with +6 dB gain should have ~+6 dB magnitude at 1 kHz and ~0 dB at DC
    const peak = computeBiquadCoefficients('peaking', 1000, 48000, 6);
    expect(biquadMagnitudeAt(peak, 1000, 48000)).toBeCloseTo(10 ** (6 / 20), 4);
    expect(biquadMagnitudeAt(peak, 20, 48000)).toBeCloseTo(1, 2);

    // Low shelf at 31 Hz with +6 dB should boost very low frequencies by ~+6 dB and leave high frequencies flat
    const lowShelf = computeBiquadCoefficients('lowshelf', 31, 48000, 6);
    expect(biquadMagnitudeAt(lowShelf, 5, 48000)).toBeCloseTo(10 ** (6 / 20), 2);
    expect(biquadMagnitudeAt(lowShelf, 10000, 48000)).toBeCloseTo(1, 3);

    // High shelf at 16 kHz with -6 dB should cut near Nyquist and leave low frequencies flat
    const highShelf = computeBiquadCoefficients('highshelf', 16000, 48000, -6);
    expect(biquadMagnitudeAt(highShelf, 22000, 48000)).toBeCloseTo(10 ** (-6 / 20), 1);
    expect(biquadMagnitudeAt(highShelf, 100, 48000)).toBeCloseTo(1, 3);
  });
});
