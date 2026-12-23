/**
 * Client-side ReplayGain 2.0 / Opus R128 loudness normalization math.
 *
 * All gain values are in dB relative to the ReplayGain 2.0 reference (-18 LUFS).
 * Opus R128 tags (-23 LUFS) are already converted to the -18 LUFS reference by the scanner.
 */

export type NormalizationMode = 'auto' | 'track' | 'album';

export interface LoudnessMetadata {
  album?: string | null;
  replayGainTrackGain?: number | null;
  replayGainTrackPeak?: number | null;
  replayGainAlbumGain?: number | null;
  replayGainAlbumPeak?: number | null;
}

export interface PlaybackNormalizationSettings {
  enabled: boolean;
  mode: NormalizationMode;
  preventClipping: boolean;
  untaggedPreampDb: number;
}

export interface GainComputationContext {
  shuffleOn: boolean;
  previousAlbum?: string | null;
  nextAlbum?: string | null;
}

export interface ComputedTrackGain {
  /** Linear amplitude multiplier to apply to audio samples (1.0 = unity / 0 dB). */
  linearGain: number;
  /** Effective gain in dB after anti-clipping limiting (0 when disabled). */
  gainDb: number;
  /** Which source produced the gain. */
  source: 'disabled' | 'album' | 'track' | 'fallback';
}

export const DEFAULT_NORMALIZATION_SETTINGS: PlaybackNormalizationSettings = {
  enabled: false,
  mode: 'auto',
  preventClipping: true,
  untaggedPreampDb: -4
};

export const PREAMP_MIN_DB = -15;
export const PREAMP_MAX_DB = 15;
export const PREAMP_STEP_DB = 0.5;

/** Hard safety cap (+20 dB) so corrupted metadata can never produce extreme gain. */
const MAX_LINEAR_GAIN = 10;

export function clampPreampDb(value: number): number {
  if (!Number.isFinite(value)) return DEFAULT_NORMALIZATION_SETTINGS.untaggedPreampDb;
  const snapped = Math.round(value * 2) / 2;
  return Math.max(PREAMP_MIN_DB, Math.min(PREAMP_MAX_DB, snapped));
}

export function dbToLinear(db: number): number {
  if (!Number.isFinite(db)) return 1;
  return 10 ** (db / 20);
}

function normalizedAlbum(album: string | null | undefined): string | null {
  const trimmed = album?.trim().toLowerCase();
  return trimmed && trimmed.length > 0 ? trimmed : null;
}

/**
 * In Auto mode, sequential playback of consecutive tracks from the same album uses album gain so
 * quiet interludes preserve their relative dynamics against louder tracks on the same album.
 * Shuffle or mixed-album queues (including radio) use track gain.
 */
export function resolveEffectiveMode(
  mode: NormalizationMode,
  trackAlbum: string | null | undefined,
  context: GainComputationContext
): 'track' | 'album' {
  if (mode === 'track') return 'track';
  if (mode === 'album') return 'album';
  if (context.shuffleOn) return 'track';

  const current = normalizedAlbum(trackAlbum);
  if (current == null) return 'track';

  const prev = normalizedAlbum(context.previousAlbum);
  const next = normalizedAlbum(context.nextAlbum);
  return current === prev || current === next ? 'album' : 'track';
}

function isFiniteNumber(value: number | null | undefined): value is number {
  return value != null && Number.isFinite(value);
}

/**
 * Computes the per-track linear gain multiplier for a track given its loudness metadata, queue
 * context, and user normalization preferences.
 */
export function computeTrackGain(
  track: LoudnessMetadata | null | undefined,
  context: GainComputationContext,
  settings: PlaybackNormalizationSettings
): ComputedTrackGain {
  if (!settings.enabled || track == null) {
    return { linearGain: 1, gainDb: 0, source: 'disabled' };
  }

  const effectiveMode = resolveEffectiveMode(settings.mode, track.album, context);

  const trackGain = isFiniteNumber(track.replayGainTrackGain) ? track.replayGainTrackGain : null;
  const trackPeak =
    isFiniteNumber(track.replayGainTrackPeak) && track.replayGainTrackPeak > 0
      ? track.replayGainTrackPeak
      : null;
  const albumGain = isFiniteNumber(track.replayGainAlbumGain) ? track.replayGainAlbumGain : null;
  const albumPeak =
    isFiniteNumber(track.replayGainAlbumPeak) && track.replayGainAlbumPeak > 0
      ? track.replayGainAlbumPeak
      : null;

  let chosenGainDb: number;
  let chosenPeak: number | null;
  let source: ComputedTrackGain['source'];

  if (effectiveMode === 'album') {
    if (albumGain != null) {
      chosenGainDb = albumGain;
      chosenPeak = albumPeak ?? trackPeak;
      source = 'album';
    } else if (trackGain != null) {
      chosenGainDb = trackGain;
      chosenPeak = trackPeak;
      source = 'track';
    } else {
      chosenGainDb = clampPreampDb(settings.untaggedPreampDb);
      chosenPeak = null;
      source = 'fallback';
    }
  } else if (trackGain != null) {
    chosenGainDb = trackGain;
    chosenPeak = trackPeak;
    source = 'track';
  } else if (albumGain != null) {
    chosenGainDb = albumGain;
    chosenPeak = albumPeak;
    source = 'album';
  } else {
    chosenGainDb = clampPreampDb(settings.untaggedPreampDb);
    chosenPeak = null;
    source = 'fallback';
  }

  let linear = dbToLinear(chosenGainDb);
  if (settings.preventClipping && chosenPeak != null && chosenPeak > 0) {
    const maxSafeGain = 1 / chosenPeak;
    if (linear > maxSafeGain) linear = maxSafeGain;
  }

  linear = Math.max(0, Math.min(MAX_LINEAR_GAIN, linear));
  const effectiveDb = linear > 0 ? 20 * Math.log10(linear) : -Infinity;

  return {
    linearGain: linear,
    gainDb: Number.isFinite(effectiveDb) ? Math.round(effectiveDb * 100) / 100 : -Infinity,
    source
  };
}
