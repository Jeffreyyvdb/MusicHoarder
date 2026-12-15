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

export interface ScrubPosition {
  time: number;
  ratio: number;
}

export interface ScrubPreviewState {
  /** Active scrub position shown by the preview, or null when hidden. */
  position: ScrubPosition | null;
  /** Whether a mouse pointer is currently hovering the preview overlay. */
  previewHovered: boolean;
  /**
   * True after Escape dismisses the preview while the pointer stays inside the shared scrub
   * region. Suppresses reopening on hover jitter until the pointer leaves the region or begins
   * dragging.
   */
  dismissed: boolean;
}

export interface ScrubPreviewDismissResult {
  next: ScrubPreviewState;
  /** True when an active preview was dismissed and Escape should not fall through. */
  dismissed: boolean;
}

export function createScrubPreviewState(): ScrubPreviewState {
  return {
    position: null,
    previewHovered: false,
    dismissed: false
  };
}

/** Updates the preview position on mouse hover unless suppressed by an Escape dismissal. */
export function scrubPreviewHover(
  state: ScrubPreviewState,
  position: ScrubPosition
): ScrubPreviewState {
  if (state.dismissed) return state;
  return {
    position,
    previewHovered: state.previewHovered,
    dismissed: false
  };
}

/** Updates the preview position on pointer drag, clearing any prior Escape dismissal. */
export function scrubPreviewDrag(
  state: ScrubPreviewState,
  position: ScrubPosition
): ScrubPreviewState {
  return {
    position,
    previewHovered: state.previewHovered,
    dismissed: false
  };
}

/** Marks the preview overlay as hovered while preserving the frozen scrub position. */
export function scrubPreviewEnterOverlay(state: ScrubPreviewState): ScrubPreviewState {
  if (state.position === null || state.previewHovered) return state;
  return {
    position: state.position,
    previewHovered: true,
    dismissed: state.dismissed
  };
}

/** Clears the overlay hover flag without dismissing the preview while still inside the region. */
export function scrubPreviewLeaveOverlay(state: ScrubPreviewState): ScrubPreviewState {
  if (!state.previewHovered) return state;
  return {
    position: state.position,
    previewHovered: false,
    dismissed: state.dismissed
  };
}

/**
 * Clears Escape suppression when a mouse pointer enters the shared scrub region from outside
 * (for example, after Escape unmounted a hovered preview above the scrubber track).
 */
export function scrubPreviewEnterRegion(state: ScrubPreviewState): ScrubPreviewState {
  if (!state.dismissed) return state;
  return {
    position: state.position,
    previewHovered: state.previewHovered,
    dismissed: false
  };
}

/** Clears the preview and resets Escape suppression when the pointer leaves the shared region. */
export function scrubPreviewLeaveRegion(): ScrubPreviewState {
  return createScrubPreviewState();
}

/** Resets preview state on lifecycle transitions (track change, hidden controls, drag cancel). */
export function resetScrubPreview(): ScrubPreviewState {
  return createScrubPreviewState();
}

/**
 * Dismisses an active scrub preview on Escape without moving pointer hover or keyboard focus,
 * keeping it suppressed until the pointer leaves the shared scrub region or starts a drag.
 */
export function dismissScrubPreview(state: ScrubPreviewState): ScrubPreviewDismissResult {
  if (state.position === null) {
    return { next: state, dismissed: false };
  }
  return {
    next: {
      position: null,
      previewHovered: false,
      dismissed: true
    },
    dismissed: true
  };
}
