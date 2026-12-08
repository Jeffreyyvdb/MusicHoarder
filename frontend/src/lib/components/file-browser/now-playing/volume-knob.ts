/** Pointer movement under this distance (in CSS px) on the rotary knob counts as a click, not a drag. */
export const KNOB_CLICK_THRESHOLD_PX = 4;

/** Volume increment/decrement per single click on the hardware step buttons or arrow keys. */
export const VOLUME_STEP = 0.05;

/** Half of the 270-degree rotary sweep (-135° at 0% to +135° at 100%, 0° at 12 o'clock). */
const HALF_SWEEP_DEG = 135;

/**
 * Maps a pointer coordinate onto the 270-degree rotary knob sweep (-135° to +135°) as a normalized
 * volume in `[0, 1]`. Clicks in the bottom dead zone clamp to `0` (left) or `1` (right). Returns
 * `null` if the rect has no area or the click lands dead-center where the angle is undefined.
 */
export function knobAngleToVolume(
  rect: Pick<DOMRect, 'left' | 'top' | 'width' | 'height'>,
  clientX: number,
  clientY: number
): number | null {
  if (rect.width <= 0 || rect.height <= 0) return null;
  const cx = rect.left + rect.width / 2;
  const cy = rect.top + rect.height / 2;
  const dx = clientX - cx;
  const dy = clientY - cy;
  if (Math.hypot(dx, dy) < 1) return null;
  // atan2(dx, -dy): 0° is 12 o'clock, -90° is 9 o'clock, +90° is 3 o'clock, ±180° is 6 o'clock.
  const deg = (Math.atan2(dx, -dy) * 180) / Math.PI;
  const clamped = Math.max(-HALF_SWEEP_DEG, Math.min(HALF_SWEEP_DEG, deg));
  return (clamped + HALF_SWEEP_DEG) / (HALF_SWEEP_DEG * 2);
}

/** Whether a pointer press and release stayed within the click threshold (not a vertical drag). */
export function isKnobClick(fromX: number, fromY: number, toX: number, toY: number): boolean {
  return Math.hypot(toX - fromX, toY - fromY) < KNOB_CLICK_THRESHOLD_PX;
}

/** Steps a normalized volume level by `delta`, clamped to `[0, 1]` without floating-point drift. */
export function stepVolumeLevel(current: number, delta: number): number {
  const next = Math.round((current + delta) * 100) / 100;
  return Math.max(0, Math.min(1, next));
}
