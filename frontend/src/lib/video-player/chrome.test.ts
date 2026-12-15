import { describe, expect, it } from 'vitest';
import {
  canHideControls,
  createScrubPreviewState,
  dismissResumeChip,
  dismissScrubPreview,
  isChromePinned,
  resetScrubPreview,
  scrubPreviewDrag,
  scrubPreviewEnterOverlay,
  scrubPreviewEnterRegion,
  scrubPreviewHover,
  scrubPreviewLeaveOverlay,
  scrubPreviewLeaveRegion,
  type ChromePinState,
  type ResumeChipState
} from './chrome.ts';

const unpinned: ChromePinState = {
  scrubbing: false,
  barFocused: false,
  osdFocused: false,
  osdHovered: false
};

describe('video player chrome pinning', () => {
  it('allows hiding while playing when nothing pins the chrome', () => {
    expect(isChromePinned(unpinned)).toBe(false);
    expect(canHideControls(true, unpinned)).toBe(true);
    expect(canHideControls(false, unpinned)).toBe(false);
  });

  it('pauses idle hide while barFocused, osdFocused, osdHovered, or scrubbing is true', () => {
    expect(canHideControls(true, { ...unpinned, barFocused: true })).toBe(false);
    expect(canHideControls(true, { ...unpinned, osdFocused: true })).toBe(false);
    expect(canHideControls(true, { ...unpinned, osdHovered: true })).toBe(false);
    expect(canHideControls(true, { ...unpinned, scrubbing: true })).toBe(false);
  });

  it('keeps chrome pinned until every pin source clears', () => {
    const bothPinned: ChromePinState = {
      barFocused: false,
      osdFocused: true,
      osdHovered: true
    };
    expect(isChromePinned(bothPinned)).toBe(true);
    expect(canHideControls(true, { ...bothPinned, osdHovered: false })).toBe(false);
    expect(canHideControls(true, { ...bothPinned, osdFocused: false })).toBe(false);
    expect(canHideControls(true, { barFocused: false, osdFocused: false, osdHovered: false })).toBe(
      true
    );
  });
});

describe('video player resume chip dismissal', () => {
  it('persists resumedAt across idle hide/show cycles until dismissed or sought', () => {
    const chip: ResumeChipState = { resumedAt: 95, osdFocused: false, osdHovered: false };
    // Idle hide can hide controls visually without clearing resumedAt.
    expect(canHideControls(true, { barFocused: false, ...chip })).toBe(true);
    expect(chip.resumedAt).toBe(95);

    const sought = dismissResumeChip(chip, 'seek');
    expect(sought.next).toEqual({ resumedAt: null, osdFocused: false, osdHovered: false });
    expect(sought.restoreFocus).toBe(false);
    expect(sought.seekToStart).toBe(false);
  });

  it('requests focus restoration and start-over seek when Start over is activated while focused', () => {
    const chip: ResumeChipState = { resumedAt: 120, osdFocused: true, osdHovered: true };
    const result = dismissResumeChip(chip, 'start-over');
    expect(result.next).toEqual({ resumedAt: null, osdFocused: false, osdHovered: false });
    expect(result.restoreFocus).toBe(true);
    expect(result.seekToStart).toBe(true);
  });

  it('requests focus restoration on Escape or dismiss button when focused, without seeking', () => {
    const focused: ResumeChipState = { resumedAt: 42, osdFocused: true, osdHovered: false };
    for (const reason of ['escape', 'dismiss'] as const) {
      const result = dismissResumeChip(focused, reason);
      expect(result.next).toEqual({ resumedAt: null, osdFocused: false, osdHovered: false });
      expect(result.restoreFocus).toBe(true);
      expect(result.seekToStart).toBe(false);
    }
  });

  it('does not request focus restoration when dismissed while unfocused', () => {
    const hoveredOnly: ResumeChipState = { resumedAt: 42, osdFocused: false, osdHovered: true };
    const result = dismissResumeChip(hoveredOnly, 'dismiss');
    expect(result.next).toEqual({ resumedAt: null, osdFocused: false, osdHovered: false });
    expect(result.restoreFocus).toBe(false);
    expect(result.seekToStart).toBe(false);
  });

  it('clears stale focus and hover flags on song change', () => {
    const chip: ResumeChipState = { resumedAt: 64, osdFocused: true, osdHovered: true };
    const result = dismissResumeChip(chip, 'song-change');
    expect(result.next).toEqual({ resumedAt: null, osdFocused: false, osdHovered: false });
    expect(result.restoreFocus).toBe(true);
    expect(result.seekToStart).toBe(false);
  });

  it('is a safe no-op when no resume chip is active', () => {
    const empty: ResumeChipState = { resumedAt: null, osdFocused: false, osdHovered: false };
    const result = dismissResumeChip(empty, 'start-over');
    expect(result.next).toEqual(empty);
    expect(result.restoreFocus).toBe(false);
    expect(result.seekToStart).toBe(false);
  });
});

describe('video player scrub preview lifecycle (WCAG 1.4.13)', () => {
  it('preserves the frozen preview across the pointer bridge between scrubber and overlay', () => {
    let state = createScrubPreviewState();
    const initialPos = { time: 45, ratio: 0.25 };

    // Hover scrubber track
    state = scrubPreviewHover(state, initialPos);
    expect(state).toEqual({ position: initialPos, previewHovered: false, dismissed: false });

    // Move onto preview overlay: position stays frozen and overlay is hovered
    state = scrubPreviewEnterOverlay(state);
    expect(state).toEqual({ position: initialPos, previewHovered: true, dismissed: false });

    // Move back off overlay toward scrubber without leaving shared region: position stays active
    state = scrubPreviewLeaveOverlay(state);
    expect(state).toEqual({ position: initialPos, previewHovered: false, dismissed: false });

    // Leave shared scrub region: preview clears
    state = scrubPreviewLeaveRegion();
    expect(state).toEqual({ position: null, previewHovered: false, dismissed: false });
  });

  it('dismisses on Escape without reopening on hover jitter until region leave or drag', () => {
    const state = scrubPreviewHover(createScrubPreviewState(), { time: 30, ratio: 0.2 });

    // Escape dismisses active preview and sets suppression flag
    const firstEscape = dismissScrubPreview(state);
    expect(firstEscape.dismissed).toBe(true);
    expect(firstEscape.next).toEqual({ position: null, previewHovered: false, dismissed: true });

    // Small pointer jitters over the scrubber do not reopen the dismissed preview
    const afterJitter = scrubPreviewHover(firstEscape.next, { time: 31, ratio: 0.205 });
    expect(afterJitter).toEqual(firstEscape.next);
    expect(afterJitter.position).toBeNull();

    // Starting a drag clears suppression and opens the preview immediately
    const dragged = scrubPreviewDrag(afterJitter, { time: 60, ratio: 0.4 });
    expect(dragged).toEqual({
      position: { time: 60, ratio: 0.4 },
      previewHovered: false,
      dismissed: false
    });

    // Dismiss again, then leave the shared region and re-enter via hover
    const secondDismiss = dismissScrubPreview(dragged);
    expect(secondDismiss.dismissed).toBe(true);
    const afterLeave = scrubPreviewLeaveRegion();
    expect(afterLeave.dismissed).toBe(false);
    const reopened = scrubPreviewHover(afterLeave, { time: 75, ratio: 0.5 });
    expect(reopened.position).toEqual({ time: 75, ratio: 0.5 });
  });

  it('clears Escape suppression when re-entering the shared region after unmounting a hovered overlay', () => {
    let state = scrubPreviewHover(createScrubPreviewState(), { time: 40, ratio: 0.3 });
    state = scrubPreviewEnterOverlay(state);

    // Dismiss while hovering the overlay (unmounts overlay above scrubber)
    const result = dismissScrubPreview(state);
    expect(result.dismissed).toBe(true);
    expect(result.next).toEqual({ position: null, previewHovered: false, dismissed: true });

    // Pointer is now outside the shared region; re-entering the region clears suppression
    const reentered = scrubPreviewEnterRegion(result.next);
    expect(reentered.dismissed).toBe(false);
    const hoveredAgain = scrubPreviewHover(reentered, { time: 50, ratio: 0.35 });
    expect(hoveredAgain.position).toEqual({ time: 50, ratio: 0.35 });
  });

  it('gives scrub preview Escape precedence before fullscreen collapse or dialog close', () => {
    const active = scrubPreviewEnterOverlay(
      scrubPreviewHover(createScrubPreviewState(), { time: 90, ratio: 0.5 })
    );

    // First Escape consumes the key to dismiss only the scrub preview
    const first = dismissScrubPreview(active);
    expect(first.dismissed).toBe(true);

    // Second Escape is a no-op so expanded fullscreen or parent dialog handles it
    const second = dismissScrubPreview(first.next);
    expect(second.dismissed).toBe(false);
    expect(second.next).toEqual(first.next);
  });

  it('pins control bar auto-hide while hovering the preview and allows hiding after dismissal or leave', () => {
    const hoveredOverlay = scrubPreviewEnterOverlay(
      scrubPreviewHover(createScrubPreviewState(), { time: 110, ratio: 0.6 })
    );
    expect(
      canHideControls(true, { ...unpinned, scrubbing: hoveredOverlay.position !== null })
    ).toBe(false);

    // Dismissing via Escape unpins auto-hide
    const afterEscape = dismissScrubPreview(hoveredOverlay).next;
    expect(canHideControls(true, { ...unpinned, scrubbing: afterEscape.position !== null })).toBe(
      true
    );

    // Leaving the shared region unpins auto-hide
    const afterLeave = scrubPreviewLeaveRegion();
    expect(canHideControls(true, { ...unpinned, scrubbing: afterLeave.position !== null })).toBe(
      true
    );

    // Lifecycle reset clears position, hover, and dismissal flags
    expect(resetScrubPreview()).toEqual(createScrubPreviewState());
  });
});
