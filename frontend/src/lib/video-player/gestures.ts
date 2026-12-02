/**
 * The YouTube-style gestures of the music-video player, as pure rules so the timing is tested here
 * and the component only wires events to them.
 */

/** How long a press (mouse, finger or Space) has to last before it counts as a hold, in ms. */
export const HOLD_MS = 400;

/** The playback rate while the picture or Space is held. */
export const HOLD_RATE = 2;

/** How close two taps must be to make a double tap, in ms. */
export const DOUBLE_TAP_MS = 300;

/** Arrow keys: each press skips this far. */
export const ARROW_SKIP_S = 5;

/** Arrow keys: presses in quick succession add up to at most this much. */
export const ARROW_BURST_CAP_S = 15;

/** A double tap on either side of the picture skips this far, and each further tap as much again. */
export const TAP_SKIP_S = 10;

/** How long after the last press a burst stays open for the next one to join it, in ms. */
export const BURST_WINDOW_MS = 700;

export type SkipDirection = -1 | 1;

export interface SkipBurst {
  /**
   * One press. Returns how far to seek now (`by`, signed seconds; 0 once the burst is at its cap)
   * and the burst's running total (`total`, signed), which is what the on-screen hint shows.
   */
  press(direction: SkipDirection, now: number): { by: number; total: number };
  /** The open burst's direction at `now`, or null when no burst is open. */
  activeDirection(now: number): SkipDirection | null;
  reset(): void;
}

/**
 * Presses that come within `windowMs` of each other, in one direction, are one burst. Its total grows
 * by `step` per press up to `cap`; a press in the other direction, or after the window, starts a new
 * one.
 */
export function createSkipBurst({
  step,
  cap = Number.POSITIVE_INFINITY,
  windowMs = BURST_WINDOW_MS
}: {
  step: number;
  cap?: number;
  windowMs?: number;
}): SkipBurst {
  let direction: SkipDirection | 0 = 0;
  let total = 0;
  let last = Number.NEGATIVE_INFINITY;

  const isOpen = (now: number) => direction !== 0 && now - last <= windowMs;

  return {
    press(dir, now) {
      if (!isOpen(now) || dir !== direction) {
        direction = dir;
        total = 0;
      }
      last = now;
      const by = Math.min(step, cap - total);
      total += by;
      return { by: by * dir, total: total * dir };
    },
    activeDirection(now) {
      return isOpen(now) ? (direction as SkipDirection) : null;
    },
    reset() {
      direction = 0;
      total = 0;
      last = Number.NEGATIVE_INFINITY;
    }
  };
}

export type TapZone = 'left' | 'center' | 'right';

/** Which third of the picture a tap landed in. */
export function tapZone(x: number, width: number): TapZone {
  if (width <= 0) return 'center';
  const ratio = x / width;
  if (ratio < 1 / 3) return 'left';
  if (ratio > 2 / 3) return 'right';
  return 'center';
}

export type TapAction =
  | { kind: 'toggle-controls' }
  | { kind: 'skip'; direction: SkipDirection }
  | { kind: 'fullscreen' };

/**
 * What a touch tap means. A tap on its own shows or hides the controls (it never pauses: the play
 * button does that). A second tap soon after on a side skips; while a side burst is open, every tap
 * on that side keeps skipping without having to be a double tap again. A double tap in the middle
 * goes fullscreen.
 */
export function classifyTap({
  zone,
  now,
  lastTap,
  burstDirection
}: {
  zone: TapZone;
  now: number;
  lastTap: { at: number; zone: TapZone } | null;
  burstDirection: SkipDirection | null;
}): TapAction {
  const side: SkipDirection | 0 = zone === 'left' ? -1 : zone === 'right' ? 1 : 0;
  if (side !== 0 && side === burstDirection) return { kind: 'skip', direction: side };
  const double = lastTap !== null && now - lastTap.at <= DOUBLE_TAP_MS && lastTap.zone === zone;
  if (!double) return { kind: 'toggle-controls' };
  return side === 0 ? { kind: 'fullscreen' } : { kind: 'skip', direction: side };
}
