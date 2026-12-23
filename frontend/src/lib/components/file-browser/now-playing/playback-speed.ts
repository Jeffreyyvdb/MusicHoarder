/**
 * Playback-speed presets shared across Now Playing menus and the transport capsule (pitch-preserved
 * — for singing/playing along, the slow end is deliberately finer-grained than the fast end).
 */
export const PLAYBACK_SPEED_OPTIONS = [0.5, 0.65, 0.75, 0.85, 1, 1.1, 1.25, 1.5] as const;

export function formatSpeedLabel(rate: number): string {
  return rate === 1 ? 'Normal' : `${rate}×`;
}

/**
 * Accessible name for playback-speed trigger pills that visually display `{rate}×`. Leading with
 * the visible rate satisfies WCAG 2.2 SC 2.5.3 (Label in Name, Technique G208) so speech-input
 * users can activate the control at 1× while still announcing "(Normal)" for screen readers.
 */
export function formatSpeedTriggerAriaLabel(rate: number): string {
  return rate === 1 ? `${rate}× (Normal), Playback speed` : `${rate}×, Playback speed`;
}
