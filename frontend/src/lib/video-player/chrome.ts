/**
 * Pure state rules for the video player's chrome visibility pinning and resume chip lifecycle,
 * kept here so idle-hide gating, persistence across idle cycles, and focus-restoration decisions
 * can be unit-tested without DOM timers.
 */

export interface ChromePinState {
  /** Whether the user is actively dragging the timeline scrubber. */
  scrubbing?: boolean;
  /** Whether keyboard focus is inside the bottom control bar. */
  barFocused: boolean;
  /** Whether keyboard focus is inside the on-screen display (resume chip). */
  osdFocused: boolean;
  /** Whether a pointer is hovering over the interactive OSD chip. */
  osdHovered: boolean;
}

/**
 * Whether interactive chrome is pinned open and must not auto-hide on idle or pointer leave.
 * Focus inside either the control bar or the resume chip, or hovering the resume chip, pins the
 * chrome so controls never vanish underneath a keyboard, pointer, or assistive-technology user.
 */
export function isChromePinned(state: ChromePinState): boolean {
  return Boolean(state.scrubbing) || state.barFocused || state.osdFocused || state.osdHovered;
}

/**
 * Whether controls may auto-hide while playing. Returns false when playback is paused or any
 * interactive chrome region is pinned.
 */
export function canHideControls(isPlaying: boolean, state: ChromePinState): boolean {
  return isPlaying && !isChromePinned(state);
}

export interface ResumeChipState {
  resumedAt: number | null;
  osdFocused: boolean;
  osdHovered: boolean;
}

export type ResumeDismissReason = 'start-over' | 'dismiss' | 'escape' | 'seek' | 'song-change';

export interface ResumeDismissResult {
  next: ResumeChipState;
  /** True when focus was inside the chip and must be restored to the playback surface. */
  restoreFocus: boolean;
  /** True when the player should seek back to 0 (Start over). */
  seekToStart: boolean;
}

/**
 * Clears the resume chip for an explicit user action or track transition.
 * Resets `osdFocused` and `osdHovered` because browsers do not fire `focusout` or `pointerleave`
 * on unmounted nodes, and requests focus restoration whenever focus was inside the chip.
 */
export function dismissResumeChip(
  state: ResumeChipState,
  reason: ResumeDismissReason
): ResumeDismissResult {
  const hadChip = state.resumedAt !== null;
  return {
    next: {
      resumedAt: null,
      osdFocused: false,
      osdHovered: false
    },
    restoreFocus: hadChip && state.osdFocused,
    seekToStart: hadChip && reason === 'start-over'
  };
}
