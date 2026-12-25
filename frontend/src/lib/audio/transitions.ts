/**
 * Track transition policy and equal-power crossfade math shared across the web player,
 * playback settings store, and native bridge configuration.
 */

export interface PlaybackTransitionSettings {
  /** Crossfade overlap duration in seconds (0 = gapless without overlap). */
  crossfadeSeconds: number;
  /** When true, consecutive tracks from the same album stay gapless even when crossfade > 0. */
  preserveAlbumGapless: boolean;
}

export const CROSSFADE_MIN_SECONDS = 0;
export const CROSSFADE_MAX_SECONDS = 12;
export const CROSSFADE_STEP_SECONDS = 1;

export const DEFAULT_TRANSITION_SETTINGS: PlaybackTransitionSettings = {
  crossfadeSeconds: 0,
  preserveAlbumGapless: true
};

export function clampCrossfadeSeconds(value: number): number {
  if (!Number.isFinite(value)) return DEFAULT_TRANSITION_SETTINGS.crossfadeSeconds;
  const snapped = Math.round(value);
  return Math.max(CROSSFADE_MIN_SECONDS, Math.min(CROSSFADE_MAX_SECONDS, snapped));
}

function normalizedAlbum(album: string | null | undefined): string | null {
  const trimmed = album?.trim().toLowerCase();
  return trimmed && trimmed.length > 0 ? trimmed : null;
}

/**
 * Returns true when two adjacent tracks belong to the same non-empty album during sequential
 * (non-shuffled) playback, matching the album-context convention used by ReplayGain Auto mode.
 */
export function areConsecutiveAlbumTracks(
  current: { album?: string | null } | null | undefined,
  next: { album?: string | null } | null | undefined,
  shuffleOn: boolean
): boolean {
  if (shuffleOn) return false;
  const currentAlbum = normalizedAlbum(current?.album);
  if (currentAlbum == null) return false;
  const nextAlbum = normalizedAlbum(next?.album);
  return nextAlbum != null && currentAlbum === nextAlbum;
}

export interface CrossfadeResolutionInput {
  crossfadeSeconds: number;
  preserveAlbumGapless: boolean;
  repeatMode: 'off' | 'all' | 'one';
  shuffleOn: boolean;
  currentAlbum?: string | null;
  nextAlbum?: string | null;
  currentDurationSeconds?: number | null;
  nextDurationSeconds?: number | null;
  airPlayWireless?: boolean;
}

/**
 * Resolves the effective crossfade duration in seconds for a transition, returning 0 when
 * crossfade must be bypassed (disabled, repeat-one, AirPlay wireless routing, consecutive album
 * tracks with album-gapless preservation enabled, or a track shorter than 2× crossfade).
 */
export function resolveCrossfadeSeconds(input: CrossfadeResolutionInput): number {
  const configured = clampCrossfadeSeconds(input.crossfadeSeconds);
  if (configured <= 0) return 0;
  if (input.repeatMode === 'one') return 0;
  if (input.airPlayWireless) return 0;
  if (
    input.preserveAlbumGapless &&
    areConsecutiveAlbumTracks(
      { album: input.currentAlbum },
      { album: input.nextAlbum },
      input.shuffleOn
    )
  ) {
    return 0;
  }

  const minTrackDuration = configured * 2;
  if (
    input.currentDurationSeconds != null &&
    Number.isFinite(input.currentDurationSeconds) &&
    input.currentDurationSeconds > 0 &&
    input.currentDurationSeconds < minTrackDuration
  ) {
    return 0;
  }
  if (
    input.nextDurationSeconds != null &&
    Number.isFinite(input.nextDurationSeconds) &&
    input.nextDurationSeconds > 0 &&
    input.nextDurationSeconds < minTrackDuration
  ) {
    return 0;
  }

  return configured;
}

/**
 * Computes equal-power crossfade gain multipliers for a normalized progress `t` in `[0, 1]`.
 * Satisfies `outgoing^2 + incoming^2 = 1` across the entire fade window.
 */
export function equalPowerGains(progress: number): { outgoing: number; incoming: number } {
  const t = Number.isFinite(progress) ? Math.max(0, Math.min(1, progress)) : 1;
  const angle = t * Math.PI * 0.5;
  return {
    outgoing: Math.cos(angle),
    incoming: Math.sin(angle)
  };
}
