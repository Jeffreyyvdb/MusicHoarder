/**
 * Playback-speed presets shared across Now Playing menus and the transport capsule (pitch-preserved
 * — for singing/playing along, the slow end is deliberately finer-grained than the fast end).
 */
export const PLAYBACK_SPEED_OPTIONS = [0.5, 0.65, 0.75, 0.85, 1, 1.1, 1.25, 1.5] as const;

export function formatSpeedLabel(rate: number): string {
  return rate === 1 ? 'Normal' : `${rate}×`;
}
