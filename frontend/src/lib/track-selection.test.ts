import { describe, expect, it, vi, beforeEach } from 'vitest';
import type { ApiSong } from '#lib/api/songs.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { createTrackSelection, MAX_TRACK_SELECTION } from './track-selection.svelte.ts';

function makeSong(id: number, title = `Track ${id}`): ApiSong {
  return {
    id,
    title,
    artist: 'Artist',
    album: 'Album',
    fileName: `${title}.flac`,
    durationSeconds: 180
  } as ApiSong;
}

function makeMouseEvent(
  opts: Partial<{ shiftKey: boolean; metaKey: boolean; ctrlKey: boolean }> = {}
): MouseEvent {
  return {
    shiftKey: Boolean(opts.shiftKey),
    metaKey: Boolean(opts.metaKey),
    ctrlKey: Boolean(opts.ctrlKey),
    preventDefault: vi.fn(),
    stopPropagation: vi.fn()
  } as unknown as MouseEvent;
}

function makeKeyboardEvent(
  key: string,
  opts: Partial<{
    metaKey: boolean;
    ctrlKey: boolean;
    target: unknown;
  }> = {}
): KeyboardEvent {
  return {
    key,
    metaKey: Boolean(opts.metaKey),
    ctrlKey: Boolean(opts.ctrlKey),
    target: opts.target ?? null,
    preventDefault: vi.fn()
  } as unknown as KeyboardEvent;
}

describe('createTrackSelection', () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it('toggles individual tracks and announces selection count via liveAnnouncer', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce').mockImplementation(() => true);
    const songs = [makeSong(10), makeSong(20), makeSong(30)];
    const selection = createTrackSelection({ tracks: () => songs });

    expect(selection.active).toBe(false);
    expect(selection.count).toBe(0);

    selection.toggle(20, 1);
    expect(selection.active).toBe(true);
    expect(selection.count).toBe(1);
    expect(selection.isSelected(20)).toBe(true);
    expect(selection.selectedSongIds).toEqual([20]);
    expect(announceSpy).toHaveBeenLastCalledWith('1 track selected.', {
      politeness: 'polite',
      channel: 'track-selection'
    });

    selection.toggle(10, 0);
    expect(selection.count).toBe(2);
    // Preserves list order regardless of selection click order.
    expect(selection.selectedSongIds).toEqual([10, 20]);
    expect(announceSpy).toHaveBeenLastCalledWith('2 tracks selected.', {
      politeness: 'polite',
      channel: 'track-selection'
    });

    selection.clear();
    expect(selection.active).toBe(false);
    expect(selection.count).toBe(0);
    expect(announceSpy).toHaveBeenLastCalledWith('Selection cleared.', {
      politeness: 'polite',
      channel: 'track-selection'
    });
  });

  it('selects contiguous ranges with Shift+Click across virtualized scroll boundaries', () => {
    vi.spyOn(liveAnnouncer, 'announce').mockImplementation(() => true);
    // Simulate a large virtualized track list of 200 items.
    const songs = Array.from({ length: 200 }, (_, i) => makeSong(i + 1));
    const selection = createTrackSelection({ tracks: () => songs });

    // Anchor at index 5 (song 6) via Cmd+Click, then Shift+Click at index 125 (song 126).
    const cmdClick = makeMouseEvent({ metaKey: true });
    expect(selection.handleRowClick(6, 5, cmdClick)).toBe(true);
    expect(selection.count).toBe(1);

    const shiftClick = makeMouseEvent({ shiftKey: true });
    expect(selection.handleRowClick(126, 125, shiftClick)).toBe(true);
    expect(selection.count).toBe(121);
    expect(selection.selectedSongIds[0]).toBe(6);
    expect(selection.selectedSongIds[selection.selectedSongIds.length - 1]).toBe(126);

    // Reverse range from anchor 5 to index 2 (songs 3..6) adds songs 3, 4, 5.
    selection.selectRange(2);
    expect(selection.isSelected(3)).toBe(true);
    expect(selection.isSelected(4)).toBe(true);
    expect(selection.isSelected(5)).toBe(true);
  });

  it('leaves plain desktop row clicks unhandled when selection mode is inactive', () => {
    const songs = [makeSong(1), makeSong(2)];
    const selection = createTrackSelection({ tracks: () => songs });

    const plainClick = makeMouseEvent();
    expect(selection.handleRowClick(1, 0, plainClick)).toBe(false);
    expect(selection.active).toBe(false);

    // Once in selection mode, plain clicks toggle selection.
    selection.enterMode();
    expect(selection.handleRowClick(1, 0, plainClick)).toBe(true);
    expect(selection.isSelected(1)).toBe(true);
  });

  it('stays in selection mode when every track is deselected, until it is cleared', () => {
    const songs = [makeSong(1), makeSong(2)];
    const selection = createTrackSelection({ tracks: () => songs });

    selection.selectAll();
    selection.selectNone();
    expect(selection.count).toBe(0);
    expect(selection.active).toBe(true);

    selection.clear();
    expect(selection.active).toBe(false);
  });

  it('handles Cmd+A / Ctrl+A up to the 1000-track batch limit and Escape to clear', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce').mockImplementation(() => true);
    const onBeforeEscapeClear = vi.fn();
    const songs = Array.from({ length: 1200 }, (_, i) => makeSong(i + 1));
    const selection = createTrackSelection({
      tracks: () => songs,
      onBeforeEscapeClear
    });

    const cmdA = makeKeyboardEvent('a', { metaKey: true });
    expect(selection.handleKeydown(cmdA)).toBe(true);
    expect(cmdA.preventDefault).toHaveBeenCalled();
    expect(selection.count).toBe(MAX_TRACK_SELECTION);
    expect(selection.atLimit).toBe(true);
    expect(selection.allSelected).toBe(false);
    expect(announceSpy).toHaveBeenLastCalledWith(
      '1,000 tracks selected (maximum batch size).',
      expect.objectContaining({ channel: 'track-selection' })
    );

    const esc = makeKeyboardEvent('Escape');
    expect(selection.handleKeydown(esc)).toBe(true);
    expect(onBeforeEscapeClear).toHaveBeenCalledTimes(1);
    expect(selection.active).toBe(false);
    expect(selection.count).toBe(0);
    expect(selection.atLimit).toBe(false);
    expect(selection.allSelected).toBe(false);
  });

  it('distinguishes full list selection from capped selection at MAX_TRACK_SELECTION', () => {
    vi.spyOn(liveAnnouncer, 'announce').mockImplementation(() => true);

    // List smaller than MAX_TRACK_SELECTION: selectAll() sets allSelected=true, atLimit=false.
    const smallSongs = Array.from({ length: 3 }, (_, i) => makeSong(i + 1));
    const smallSelection = createTrackSelection({ tracks: () => smallSongs });
    expect(smallSelection.allSelected).toBe(false);
    expect(smallSelection.atLimit).toBe(false);

    smallSelection.selectAll();
    expect(smallSelection.count).toBe(3);
    expect(smallSelection.allSelected).toBe(true);
    expect(smallSelection.atLimit).toBe(false);

    // List equal to MAX_TRACK_SELECTION: selectAll() sets both allSelected=true and atLimit=true.
    const exactSongs = Array.from({ length: MAX_TRACK_SELECTION }, (_, i) => makeSong(i + 1));
    const exactSelection = createTrackSelection({ tracks: () => exactSongs });
    exactSelection.selectAll();
    expect(exactSelection.count).toBe(MAX_TRACK_SELECTION);
    expect(exactSelection.allSelected).toBe(true);
    expect(exactSelection.atLimit).toBe(true);

    // List above MAX_TRACK_SELECTION (1,500 tracks): selectAll() caps at 1,000 with allSelected=false, atLimit=true.
    const largeSongs = Array.from({ length: 1500 }, (_, i) => makeSong(i + 1));
    const largeSelection = createTrackSelection({ tracks: () => largeSongs });
    largeSelection.selectAll();
    expect(largeSelection.count).toBe(MAX_TRACK_SELECTION);
    expect(largeSelection.atLimit).toBe(true);
    expect(largeSelection.allSelected).toBe(false);
    expect(largeSelection.isSelected(1000)).toBe(true);
    expect(largeSelection.isSelected(1001)).toBe(false);

    // Toggling an unselected track beyond the cap is ignored and keeps atLimit=true.
    largeSelection.toggle(1001, 1000);
    expect(largeSelection.count).toBe(MAX_TRACK_SELECTION);
    expect(largeSelection.isSelected(1001)).toBe(false);
    expect(largeSelection.atLimit).toBe(true);
    expect(largeSelection.allSelected).toBe(false);

    // Deselecting one track drops below the cap.
    largeSelection.toggle(1, 0);
    expect(largeSelection.count).toBe(MAX_TRACK_SELECTION - 1);
    expect(largeSelection.atLimit).toBe(false);
    expect(largeSelection.allSelected).toBe(false);

    // Clearing resets both flags.
    largeSelection.clear();
    expect(largeSelection.active).toBe(false);
    expect(largeSelection.count).toBe(0);
    expect(largeSelection.atLimit).toBe(false);
    expect(largeSelection.allSelected).toBe(false);
  });

  it('toggles selection mode and invokes dismiss handoff before clearing active selection', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce').mockImplementation(() => true);
    const events: string[] = [];
    const songs = [makeSong(1), makeSong(2)];
    const selection = createTrackSelection({
      tracks: () => songs,
      onBeforeEscapeClear: () => {
        events.push(`handoff:active=${selection.active}:count=${selection.count}`);
      }
    });

    // Inactive -> enters selection mode without invoking dismiss handoff.
    selection.toggleMode();
    expect(selection.active).toBe(true);
    expect(selection.count).toBe(0);
    expect(events).toEqual([]);

    // Active with 0 tracks selected -> runs handoff while still active, then clears.
    selection.toggleMode();
    expect(events).toEqual(['handoff:active=true:count=0']);
    expect(selection.active).toBe(false);
    expect(selection.count).toBe(0);
    expect(announceSpy).toHaveBeenLastCalledWith('Selection cleared.', {
      politeness: 'polite',
      channel: 'track-selection'
    });

    // Active with selected tracks -> runs handoff before clearing tracks and mode.
    selection.toggle(1, 0);
    selection.toggleMode();
    expect(events).toEqual(['handoff:active=true:count=0', 'handoff:active=true:count=1']);
    expect(selection.active).toBe(false);
    expect(selection.count).toBe(0);
    expect(announceSpy).toHaveBeenLastCalledWith('Selection cleared.', {
      politeness: 'polite',
      channel: 'track-selection'
    });
  });

  it('ignores Cmd+A and Escape when focus is inside a text input', () => {
    const songs = [makeSong(1), makeSong(2)];
    const selection = createTrackSelection({ tracks: () => songs });
    const inputTarget = { tagName: 'INPUT', isContentEditable: false };

    const ctrlA = makeKeyboardEvent('a', { ctrlKey: true, target: inputTarget });
    expect(selection.handleKeydown(ctrlA)).toBe(false);
    expect(selection.count).toBe(0);

    selection.toggle(1, 0);
    const esc = makeKeyboardEvent('Escape', { target: inputTarget });
    expect(selection.handleKeydown(esc)).toBe(false);
    expect(selection.count).toBe(1);
  });

  describe('when the visible tracks change', () => {
    const all = [1, 2, 3, 4, 5, 6].map((id) => makeSong(id));

    it('drops tracks a search has hidden once the selection changes', () => {
      let visible = all;
      const selection = createTrackSelection({ tracks: () => visible });
      selection.toggle(1, 0);
      selection.toggle(2, 1);

      visible = all.slice(3);
      expect(selection.count).toBe(0);
      selection.toggle(5, 1);

      visible = all;
      expect(selection.selectedSongIds).toEqual([5]);
    });

    it('does not count hidden tracks towards the limit', () => {
      let visible = all.slice(0, 2);
      const selection = createTrackSelection({ tracks: () => visible, maxSelection: 2 });
      selection.selectAll();

      visible = all.slice(3);
      selection.toggle(4, 0);
      expect(selection.selectedSongIds).toEqual([4]);
    });

    it('extends a range from the same song after a sort', () => {
      let visible = all;
      const selection = createTrackSelection({ tracks: () => visible });
      selection.toggle(2, 1);

      visible = all.toReversed();
      selection.selectRange(2);
      expect(selection.selectedSongIds).toEqual([4, 3, 2]);
    });
  });
});
