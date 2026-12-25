import { describe, expect, it } from 'vitest';
import {
  areConsecutiveAlbumTracks,
  clampCrossfadeSeconds,
  CROSSFADE_MAX_SECONDS,
  CROSSFADE_MIN_SECONDS,
  equalPowerGains,
  resolveCrossfadeSeconds
} from './transitions.ts';

describe('transitions math and policy', () => {
  it('clamps crossfade duration to valid integer bounds', () => {
    expect(clampCrossfadeSeconds(-5)).toBe(CROSSFADE_MIN_SECONDS);
    expect(clampCrossfadeSeconds(0)).toBe(0);
    expect(clampCrossfadeSeconds(4.4)).toBe(4);
    expect(clampCrossfadeSeconds(4.6)).toBe(5);
    expect(clampCrossfadeSeconds(30)).toBe(CROSSFADE_MAX_SECONDS);
    expect(clampCrossfadeSeconds(Number.NaN)).toBe(0);
  });

  it('detects consecutive album tracks only when sequential and album names match', () => {
    expect(areConsecutiveAlbumTracks({ album: 'Dark Side' }, { album: ' dark side ' }, false)).toBe(
      true
    );
    expect(areConsecutiveAlbumTracks({ album: 'Dark Side' }, { album: 'Dark Side' }, true)).toBe(
      false
    );
    expect(areConsecutiveAlbumTracks({ album: 'Album A' }, { album: 'Album B' }, false)).toBe(
      false
    );
    expect(areConsecutiveAlbumTracks({ album: '' }, { album: '' }, false)).toBe(false);
    expect(areConsecutiveAlbumTracks({ album: null }, { album: null }, false)).toBe(false);
  });

  it('bypasses crossfade for repeat-one, AirPlay, consecutive album tracks, and short tracks', () => {
    const base = {
      crossfadeSeconds: 6,
      preserveAlbumGapless: true,
      repeatMode: 'off' as const,
      shuffleOn: false,
      currentAlbum: 'Album A',
      nextAlbum: 'Album B',
      currentDurationSeconds: 180,
      nextDurationSeconds: 200,
      airPlayWireless: false
    };

    expect(resolveCrossfadeSeconds(base)).toBe(6);
    expect(resolveCrossfadeSeconds({ ...base, crossfadeSeconds: 0 })).toBe(0);
    expect(resolveCrossfadeSeconds({ ...base, repeatMode: 'one' })).toBe(0);
    expect(resolveCrossfadeSeconds({ ...base, airPlayWireless: true })).toBe(0);

    // Same album with preserveAlbumGapless enabled -> bypass
    expect(resolveCrossfadeSeconds({ ...base, nextAlbum: 'Album A' })).toBe(0);
    // Same album while shuffled -> allow crossfade
    expect(resolveCrossfadeSeconds({ ...base, nextAlbum: 'Album A', shuffleOn: true })).toBe(6);
    // Same album with preserveAlbumGapless disabled -> allow crossfade
    expect(
      resolveCrossfadeSeconds({ ...base, nextAlbum: 'Album A', preserveAlbumGapless: false })
    ).toBe(6);

    // Track shorter than 2x crossfade (6 * 2 = 12s) -> bypass
    expect(resolveCrossfadeSeconds({ ...base, currentDurationSeconds: 11.9 })).toBe(0);
    expect(resolveCrossfadeSeconds({ ...base, nextDurationSeconds: 10 })).toBe(0);
    expect(
      resolveCrossfadeSeconds({ ...base, currentDurationSeconds: 12, nextDurationSeconds: 12 })
    ).toBe(6);
  });

  it('computes equal-power crossfade gains satisfying outgoing^2 + incoming^2 = 1', () => {
    expect(equalPowerGains(0)).toEqual({ outgoing: 1, incoming: 0 });
    const mid = equalPowerGains(0.5);
    expect(mid.outgoing).toBeCloseTo(Math.SQRT1_2, 6);
    expect(mid.incoming).toBeCloseTo(Math.SQRT1_2, 6);
    expect(mid.outgoing ** 2 + mid.incoming ** 2).toBeCloseTo(1, 6);

    const end = equalPowerGains(1);
    expect(end.outgoing).toBeCloseTo(0, 6);
    expect(end.incoming).toBeCloseTo(1, 6);
  });
});
