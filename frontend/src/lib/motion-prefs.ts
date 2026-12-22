/**
 * Zero-dependency motion constants and reduced-motion preference check.
 * Kept separate from `motion.ts` so callers that only use Web Animations API or CSS curves
 * (like `mode-motion.ts`) do not pull `svelte/transition` into their bundle.
 */

/** px/ms. A release faster than this dismisses however short the drag was — a flick. */
export const DISMISS_VELOCITY = 0.11;

/** Fast start, long settle: things responding to a tap. */
export const EASE_OUT = 'cubic-bezier(0.23, 1, 0.32, 1)';

/** Things that move across the screen rather than appear or leave: a reorder. */
export const EASE_IN_OUT = 'cubic-bezier(0.77, 0, 0.175, 1)';

/** Presentations and dismissals — sheets, the Now Playing overlay, spring-backs. */
export const EASE_PRESENT = 'cubic-bezier(0.32, 0.72, 0, 1)';

/**
 * True when the person asked for Reduce Motion. SSR-safe (false on the server). Read it at the
 * moment of animating rather than caching it: the setting can change while the app is open.
 */
export function prefersReducedMotion(): boolean {
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return false;
  return window.matchMedia('(prefers-reduced-motion: reduce)').matches;
}
