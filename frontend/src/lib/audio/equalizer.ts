/**
 * Shared 10-band ISO graphic equalizer model, built-in presets and headroom compensation.
 *
 * Frequencies and filter topologies are kept identical across Web Audio, iOS (AVFoundation),
 * and Android (Media3 ExoPlayer).
 */

export const EQUALIZER_BAND_COUNT = 10;

export const EQUALIZER_FREQUENCIES = [
  31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000
] as const;

export type EqualizerFilterType = 'lowshelf' | 'peaking' | 'highshelf';

export interface EqualizerBandMeta {
  readonly index: number;
  readonly frequency: (typeof EQUALIZER_FREQUENCIES)[number];
  readonly label: string;
  readonly shortLabel: string;
  readonly filterType: EqualizerFilterType;
}

export const EQUALIZER_BANDS: readonly EqualizerBandMeta[] = [
  { index: 0, frequency: 31, label: '31 Hz', shortLabel: '31', filterType: 'lowshelf' },
  { index: 1, frequency: 62, label: '62 Hz', shortLabel: '62', filterType: 'peaking' },
  { index: 2, frequency: 125, label: '125 Hz', shortLabel: '125', filterType: 'peaking' },
  { index: 3, frequency: 250, label: '250 Hz', shortLabel: '250', filterType: 'peaking' },
  { index: 4, frequency: 500, label: '500 Hz', shortLabel: '500', filterType: 'peaking' },
  { index: 5, frequency: 1000, label: '1 kHz', shortLabel: '1k', filterType: 'peaking' },
  { index: 6, frequency: 2000, label: '2 kHz', shortLabel: '2k', filterType: 'peaking' },
  { index: 7, frequency: 4000, label: '4 kHz', shortLabel: '4k', filterType: 'peaking' },
  { index: 8, frequency: 8000, label: '8 kHz', shortLabel: '8k', filterType: 'peaking' },
  { index: 9, frequency: 16000, label: '16 kHz', shortLabel: '16k', filterType: 'highshelf' }
] as const;

/** Standard 1-octave peaking Q factor (~1.4142). */
export const EQUALIZER_PEAKING_Q = Math.SQRT2;

export const EQUALIZER_MIN_DB = -12;
export const EQUALIZER_MAX_DB = 12;
export const EQUALIZER_STEP_DB = 0.5;

export type EqualizerBands = [
  number,
  number,
  number,
  number,
  number,
  number,
  number,
  number,
  number,
  number
];

export type BuiltInEqualizerPresetId =
  | 'flat'
  | 'bass-boost'
  | 'vocal'
  | 'acoustic'
  | 'electronic'
  | 'rock'
  | 'treble-boost';

export type EqualizerPresetId = BuiltInEqualizerPresetId | 'custom';

export interface EqualizerPresetDefinition {
  readonly id: EqualizerPresetId;
  readonly label: string;
  readonly bands: readonly number[] | null;
}

export const EQUALIZER_PRESET_BANDS: Record<BuiltInEqualizerPresetId, readonly number[]> = {
  flat: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  'bass-boost': [6, 5, 4, 2, 0, 0, 0, 0, 0, 0],
  vocal: [-2, -1, 0, 2, 4, 4, 3, 1, 0, -1],
  acoustic: [3, 2, 1, 1, 2, 2, 3, 3, 2, 1],
  electronic: [4, 3, 1, 0, -1, 1, 2, 3, 4, 3],
  rock: [4, 3, 2, 0, -1, 0, 2, 3, 4, 4],
  'treble-boost': [0, 0, 0, 0, 0, 1, 2, 4, 5, 6]
};

export const EQUALIZER_PRESETS: readonly EqualizerPresetDefinition[] = [
  { id: 'flat', label: 'Flat', bands: EQUALIZER_PRESET_BANDS.flat },
  { id: 'bass-boost', label: 'Bass Boost', bands: EQUALIZER_PRESET_BANDS['bass-boost'] },
  { id: 'vocal', label: 'Vocal', bands: EQUALIZER_PRESET_BANDS.vocal },
  { id: 'acoustic', label: 'Acoustic', bands: EQUALIZER_PRESET_BANDS.acoustic },
  { id: 'electronic', label: 'Electronic', bands: EQUALIZER_PRESET_BANDS.electronic },
  { id: 'rock', label: 'Rock', bands: EQUALIZER_PRESET_BANDS.rock },
  { id: 'treble-boost', label: 'Treble Boost', bands: EQUALIZER_PRESET_BANDS['treble-boost'] },
  { id: 'custom', label: 'Custom', bands: null }
] as const;

export const VALID_EQUALIZER_PRESETS = new Set<EqualizerPresetId>(
  EQUALIZER_PRESETS.map((preset) => preset.id)
);

export interface EqualizerSettings {
  enabled: boolean;
  preset: EqualizerPresetId;
  bands: EqualizerBands;
}

export const FLAT_EQUALIZER_BANDS: EqualizerBands = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

export const DEFAULT_EQUALIZER_SETTINGS: EqualizerSettings = {
  enabled: false,
  preset: 'flat',
  bands: [...FLAT_EQUALIZER_BANDS] as EqualizerBands
};

export function clampBandGainDb(value: number): number {
  if (!Number.isFinite(value)) return 0;
  const snapped = Math.round(value * 2) / 2;
  const clamped = Math.max(EQUALIZER_MIN_DB, Math.min(EQUALIZER_MAX_DB, snapped));
  return clamped === 0 ? 0 : clamped;
}

export function normalizeEqualizerBands(
  bands: readonly number[] | null | undefined
): EqualizerBands {
  const result = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0] as EqualizerBands;
  if (!Array.isArray(bands)) return result;
  for (let i = 0; i < EQUALIZER_BAND_COUNT; i++) {
    result[i] = clampBandGainDb(typeof bands[i] === 'number' ? bands[i] : 0);
  }
  return result;
}

export function getPresetBands(preset: BuiltInEqualizerPresetId): EqualizerBands {
  return [...EQUALIZER_PRESET_BANDS[preset]] as EqualizerBands;
}

export function isBuiltInPreset(preset: EqualizerPresetId): preset is BuiltInEqualizerPresetId {
  return preset !== 'custom' && preset in EQUALIZER_PRESET_BANDS;
}

export function isFlatEqualizer(bands: readonly number[]): boolean {
  for (let i = 0; i < EQUALIZER_BAND_COUNT; i++) {
    if (Math.abs(bands[i] ?? 0) >= 0.01) return false;
  }
  return true;
}

/**
 * Computes automatic headroom attenuation (in dB, <= 0) equal to the negative of the largest
 * positive band boost. Prevents digital clipping when boosted EQ bands combine with ReplayGain.
 */
export function computeEqualizerHeadroomDb(bands: readonly number[], enabled: boolean): number {
  if (!enabled) return 0;
  let maxBoost = 0;
  for (let i = 0; i < EQUALIZER_BAND_COUNT; i++) {
    const gain = clampBandGainDb(bands[i] ?? 0);
    if (gain > maxBoost) maxBoost = gain;
  }
  return maxBoost > 0 ? -maxBoost : 0;
}

export function computeEqualizerHeadroomLinear(bands: readonly number[], enabled: boolean): number {
  const headroomDb = computeEqualizerHeadroomDb(bands, enabled);
  return headroomDb === 0 ? 1 : 10 ** (headroomDb / 20);
}
