import { describe, expect, it } from 'vitest';
import {
  clampPreampDb,
  computeTrackGain,
  dbToLinear,
  DEFAULT_NORMALIZATION_SETTINGS,
  PREAMP_MAX_DB,
  PREAMP_MIN_DB,
  resolveEffectiveMode,
  type LoudnessMetadata,
  type PlaybackNormalizationSettings
} from './replay-gain';

const enabled = (
  overrides: Partial<PlaybackNormalizationSettings> = {}
): PlaybackNormalizationSettings => ({
  ...DEFAULT_NORMALIZATION_SETTINGS,
  enabled: true,
  ...overrides
});

describe('dbToLinear & clampPreampDb', () => {
  it('converts dB to linear amplitude multipliers', () => {
    expect(dbToLinear(0)).toBeCloseTo(1, 6);
    expect(dbToLinear(-6)).toBeCloseTo(0.501187, 5);
    expect(dbToLinear(6)).toBeCloseTo(1.995262, 5);
    expect(dbToLinear(-12)).toBeCloseTo(0.251189, 5);
    expect(dbToLinear(NaN)).toBe(1);
  });

  it('clamps and snaps fallback pre-amp to 0.5 dB increments within [-15, +15]', () => {
    expect(clampPreampDb(-4.0)).toBe(-4.0);
    expect(clampPreampDb(-4.3)).toBe(-4.5);
    expect(clampPreampDb(2.24)).toBe(2.0);
    expect(clampPreampDb(-99)).toBe(PREAMP_MIN_DB);
    expect(clampPreampDb(99)).toBe(PREAMP_MAX_DB);
    expect(clampPreampDb(Number.NaN)).toBe(DEFAULT_NORMALIZATION_SETTINGS.untaggedPreampDb);
  });
});

describe('resolveEffectiveMode', () => {
  it('honours explicit track and album modes regardless of queue context', () => {
    expect(
      resolveEffectiveMode('track', 'Album A', {
        shuffleOn: false,
        previousAlbum: 'Album A',
        nextAlbum: 'Album A'
      })
    ).toBe('track');
    expect(
      resolveEffectiveMode('album', 'Album A', {
        shuffleOn: true,
        previousAlbum: 'Album B',
        nextAlbum: 'Album C'
      })
    ).toBe('album');
  });

  it('in Auto mode uses album gain for consecutive same-album tracks and track gain for shuffle or mixed queues', () => {
    expect(
      resolveEffectiveMode('auto', 'Dark Side', {
        shuffleOn: false,
        previousAlbum: 'dark side',
        nextAlbum: null
      })
    ).toBe('album');
    expect(
      resolveEffectiveMode('auto', 'Dark Side', {
        shuffleOn: false,
        previousAlbum: null,
        nextAlbum: 'Dark Side'
      })
    ).toBe('album');
    expect(
      resolveEffectiveMode('auto', 'Dark Side', {
        shuffleOn: true,
        previousAlbum: 'Dark Side',
        nextAlbum: 'Dark Side'
      })
    ).toBe('track');
    expect(
      resolveEffectiveMode('auto', 'Dark Side', {
        shuffleOn: false,
        previousAlbum: 'Other Album',
        nextAlbum: 'Third Album'
      })
    ).toBe('track');
    expect(
      resolveEffectiveMode('auto', '', {
        shuffleOn: false,
        previousAlbum: '',
        nextAlbum: ''
      })
    ).toBe('track');
  });
});

describe('computeTrackGain', () => {
  const loudTrack: LoudnessMetadata = {
    album: 'Mastered Loud',
    replayGainTrackGain: -9.5,
    replayGainTrackPeak: 0.998,
    replayGainAlbumGain: -8.0,
    replayGainAlbumPeak: 1.0
  };

  const quietTrack: LoudnessMetadata = {
    album: 'Quiet Acoustic',
    replayGainTrackGain: 6.0,
    replayGainTrackPeak: 0.8,
    replayGainAlbumGain: 4.0,
    replayGainAlbumPeak: 0.9
  };

  it('returns unity gain when normalization is disabled', () => {
    const result = computeTrackGain(
      loudTrack,
      { shuffleOn: false },
      { ...DEFAULT_NORMALIZATION_SETTINGS, enabled: false }
    );
    expect(result).toEqual({ linearGain: 1, gainDb: 0, source: 'disabled' });
  });

  it('attenuates loud tracks using track gain in Track mode and album gain in Album mode', () => {
    const trackResult = computeTrackGain(
      loudTrack,
      { shuffleOn: false, nextAlbum: 'Mastered Loud' },
      enabled({ mode: 'track' })
    );
    expect(trackResult.source).toBe('track');
    expect(trackResult.linearGain).toBeCloseTo(dbToLinear(-9.5), 5);
    expect(trackResult.gainDb).toBeCloseTo(-9.5, 2);

    const albumResult = computeTrackGain(
      loudTrack,
      { shuffleOn: true },
      enabled({ mode: 'album' })
    );
    expect(albumResult.source).toBe('album');
    expect(albumResult.linearGain).toBeCloseTo(dbToLinear(-8.0), 5);
  });

  it('selects album gain for consecutive same-album tracks and track gain for shuffle in Auto mode', () => {
    const albumSequential = computeTrackGain(
      loudTrack,
      { shuffleOn: false, nextAlbum: 'Mastered Loud' },
      enabled({ mode: 'auto' })
    );
    expect(albumSequential.source).toBe('album');
    expect(albumSequential.linearGain).toBeCloseTo(dbToLinear(-8.0), 5);

    const shuffled = computeTrackGain(
      loudTrack,
      { shuffleOn: true, nextAlbum: 'Mastered Loud' },
      enabled({ mode: 'auto' })
    );
    expect(shuffled.source).toBe('track');
    expect(shuffled.linearGain).toBeCloseTo(dbToLinear(-9.5), 5);
  });

  it('clamps positive gain to 1 / peak when preventClipping is enabled and allows full boost when off', () => {
    // +6 dB is ~1.995x linear, but peak is 0.8 so max safe gain is 1 / 0.8 = 1.25x (+1.94 dB)
    const protectedGain = computeTrackGain(
      quietTrack,
      { shuffleOn: false },
      enabled({ mode: 'track', preventClipping: true })
    );
    expect(protectedGain.linearGain).toBeCloseTo(1.25, 5);
    expect(protectedGain.gainDb).toBeCloseTo(1.94, 2);

    const unprotectedGain = computeTrackGain(
      quietTrack,
      { shuffleOn: false },
      enabled({ mode: 'track', preventClipping: false })
    );
    expect(unprotectedGain.linearGain).toBeCloseTo(dbToLinear(6.0), 5);
    expect(unprotectedGain.gainDb).toBeCloseTo(6.0, 2);
  });

  it('falls back to track gain when album gain is missing and vice versa', () => {
    const trackOnly: LoudnessMetadata = {
      album: 'Single',
      replayGainTrackGain: -3.0,
      replayGainTrackPeak: 0.95
    };
    const result = computeTrackGain(trackOnly, { shuffleOn: false }, enabled({ mode: 'album' }));
    expect(result.source).toBe('track');
    expect(result.linearGain).toBeCloseTo(dbToLinear(-3.0), 5);
  });

  it('applies untagged fallback pre-amp (default -4.0 dB) when a track has no ReplayGain tags', () => {
    const untagged: LoudnessMetadata = { album: 'Unknown' };
    const defaultFallback = computeTrackGain(untagged, { shuffleOn: false }, enabled());
    expect(defaultFallback.source).toBe('fallback');
    expect(defaultFallback.gainDb).toBeCloseTo(-4.0, 2);
    expect(defaultFallback.linearGain).toBeCloseTo(dbToLinear(-4.0), 5);

    const customFallback = computeTrackGain(
      untagged,
      { shuffleOn: false },
      enabled({ untaggedPreampDb: -6.5 })
    );
    expect(customFallback.source).toBe('fallback');
    expect(customFallback.linearGain).toBeCloseTo(dbToLinear(-6.5), 5);
  });
});
