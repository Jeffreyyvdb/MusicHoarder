import type { SleepTimerMode } from '#lib/stores/player.svelte.ts';

/** Sleep timer duration presets in minutes. */
export const SLEEP_TIMER_PRESETS = [15, 30, 45, 60] as const;

/** Step in minutes for the plus/minus sleep timer adjustment controls. */
export const SLEEP_TIMER_STEP_MINUTES = 5;

/** Format remaining countdown seconds as `M:SS` or `H:MM:SS`. */
export function formatSleepTimerRemaining(seconds: number): string {
  const clamped = Math.max(0, Math.ceil(seconds));
  const hours = Math.floor(clamped / 3600);
  const minutes = Math.floor((clamped % 3600) / 60);
  const secs = clamped % 60;
  const paddedSecs = String(secs).padStart(2, '0');
  if (hours > 0) {
    return `${hours}:${String(minutes).padStart(2, '0')}:${paddedSecs}`;
  }
  return `${minutes}:${paddedSecs}`;
}

/** Compact status label for the sleep timer submenu trigger, or null when inactive. */
export function formatSleepTimerStatus(
  mode: SleepTimerMode,
  remainingSeconds: number
): string | null {
  if (mode === 'duration') return formatSleepTimerRemaining(remainingSeconds);
  if (mode === 'end_of_track') return 'End of track';
  return null;
}

/** Whether subtracting one step leaves positive time remaining on a duration timer. */
export function canSubtractSleepTimer(remainingSeconds: number): boolean {
  return remainingSeconds > SLEEP_TIMER_STEP_MINUTES * 60;
}

/**
 * Accessible name for inline sleep-timer trigger pills. Leads with the visible status text so
 * speech-input users can activate the control by its visible label (WCAG 2.2 SC 2.5.3).
 */
export function formatSleepTimerTriggerAriaLabel(
  mode: SleepTimerMode,
  remainingSeconds: number
): string {
  const status = formatSleepTimerStatus(mode, remainingSeconds);
  return status ? `${status}, Sleep timer` : 'Sleep timer';
}
