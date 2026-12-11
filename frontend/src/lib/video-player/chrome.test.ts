import { describe, expect, it } from 'vitest';
import {
  canHideControls,
  dismissResumeChip,
  isChromePinned,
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
