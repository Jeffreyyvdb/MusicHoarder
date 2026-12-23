/**
 * Pure state machine separating track-start play reporting from scrobble qualification.
 *
 * Rules:
 * - Now Playing fires once when a track starts playing.
 * - Tracks shorter than 30 seconds never trigger a completed scrobble.
 * - A completed scrobble fires once after listening to at least 50% of the track's duration or
 *   4 minutes (240 seconds), whichever comes first.
 * - Forward listening time is accumulated from small continuous position advances so seeking
 *   straight to the end or skipping at 10 seconds never submits a false scrobble.
 */

export const MIN_SCROBBLE_DURATION_SECONDS = 30;
export const MAX_SCROBBLE_THRESHOLD_SECONDS = 240;
/** Largest single `timeupdate` advance counted as continuous playback (filters out seeks). */
const MAX_CONTIGUOUS_STEP_SECONDS = 5;

export interface ScrobbleSubmission {
  songId: number;
  playedAtUtc: string;
  listenedSeconds: number;
}

interface ActiveListen {
  songId: number;
  startedAtUtc: string;
  durationSeconds: number;
  accumulatedSeconds: number;
  lastPositionSeconds: number | null;
  nowPlayingSent: boolean;
  scrobbleSent: boolean;
}

export function scrobbleThresholdSeconds(durationSeconds: number): number | null {
  if (!Number.isFinite(durationSeconds) || durationSeconds < MIN_SCROBBLE_DURATION_SECONDS) {
    return null;
  }
  return Math.min(durationSeconds * 0.5, MAX_SCROBBLE_THRESHOLD_SECONDS);
}

export class ScrobbleTracker {
  private active: ActiveListen | null = null;

  /**
   * Begins tracking a fresh listen of `songId`. Returns true when the caller should dispatch
   * a Now Playing update.
   */
  startTrack(songId: number, durationSeconds = 0, now: Date = new Date()): boolean {
    this.active = {
      songId,
      startedAtUtc: now.toISOString(),
      durationSeconds:
        Number.isFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : 0,
      accumulatedSeconds: 0,
      lastPositionSeconds: null,
      nowPlayingSent: true,
      scrobbleSent: false
    };
    return true;
  }

  /**
   * Records a `timeupdate` tick. Returns a {@link ScrobbleSubmission} once the current track
   * crosses its 50% or 4-minute qualification threshold, or `null` otherwise.
   */
  recordProgress(
    songId: number,
    currentPositionSeconds: number,
    durationSeconds: number,
    isPlaying: boolean
  ): ScrobbleSubmission | null {
    const state = this.active;
    if (!state || state.songId !== songId) return null;

    if (Number.isFinite(durationSeconds) && durationSeconds > 0) {
      state.durationSeconds = durationSeconds;
    }

    if (!Number.isFinite(currentPositionSeconds) || currentPositionSeconds < 0) {
      return null;
    }

    if (!isPlaying) {
      state.lastPositionSeconds = currentPositionSeconds;
      return null;
    }

    if (state.lastPositionSeconds !== null) {
      const delta = currentPositionSeconds - state.lastPositionSeconds;
      if (delta > 0 && delta <= MAX_CONTIGUOUS_STEP_SECONDS) {
        state.accumulatedSeconds += delta;
      }
    }
    state.lastPositionSeconds = currentPositionSeconds;

    if (state.scrobbleSent) return null;

    const threshold = scrobbleThresholdSeconds(state.durationSeconds);
    if (threshold === null) return null;

    if (state.accumulatedSeconds >= threshold) {
      state.scrobbleSent = true;
      return {
        songId: state.songId,
        playedAtUtc: state.startedAtUtc,
        listenedSeconds: Math.round(state.accumulatedSeconds)
      };
    }

    return null;
  }

  /** Clears tracking state (e.g. when playback stops or switches to a catalog preview). */
  reset(): void {
    this.active = null;
  }
}
