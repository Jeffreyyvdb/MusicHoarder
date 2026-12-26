import type { ApiSong } from '#lib/api/songs.ts';
import { trackSelectionAnnouncement } from '#lib/announcements.ts';
import { isImeKeystroke } from '#lib/keyboard.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

/** Matches the API's per-request playlist batch cap (`PlaylistsEndpoints.MaxSongsPerRequest`). */
export const MAX_TRACK_SELECTION = 1000;

const SELECTION_ANNOUNCER_CHANNEL = 'track-selection';
const EDITABLE_TAGS = new Set(['INPUT', 'TEXTAREA', 'SELECT']);
const EDITABLE_ROLE_SELECTOR = '[role="textbox"], [role="combobox"], [role="searchbox"]';
const OPEN_OVERLAY_SELECTOR =
  '[role="dialog"][data-state="open"], [role="alertdialog"][data-state="open"], [role="menu"][data-state="open"]';

type TargetLike = {
  tagName?: unknown;
  isContentEditable?: unknown;
  closest?: (selector: string) => Element | null;
};

function isEditableEventTarget(target: EventTarget | null): boolean {
  const el = target as TargetLike | null;
  if (!el) return false;
  const tag = typeof el.tagName === 'string' ? el.tagName.toUpperCase() : '';
  if (EDITABLE_TAGS.has(tag)) return true;
  if (el.isContentEditable) return true;
  if (typeof el.closest === 'function') {
    if (el.closest('[contenteditable]:not([contenteditable="false"])')) return true;
    if (el.closest(EDITABLE_ROLE_SELECTOR)) return true;
  }
  return false;
}

function hasOpenOverlay(): boolean {
  if (typeof document === 'undefined' || typeof document.querySelector !== 'function') return false;
  return Boolean(document.querySelector(OPEN_OVERLAY_SELECTOR));
}

function clearBrowserTextSelection(): void {
  if (typeof window !== 'undefined' && typeof window.getSelection === 'function') {
    window.getSelection()?.removeAllRanges();
  }
}

export interface TrackSelectionOptions {
  /** Current ordered track list (e.g. `() => view.sorted` or `() => displayedSongs`). */
  tracks: () => readonly ApiSong[];
  /** Maximum number of tracks that can be selected at once (defaults to 1000). */
  maxSelection?: number;
  /** Optional hook invoked right before clearing via Escape or `toggleMode()` so focus can be handed off. */
  onBeforeEscapeClear?: () => void;
}

export interface TrackSelection {
  readonly count: number;
  /** True when explicitly in selection mode (e.g. mobile "Select" button) OR at least one track is selected. */
  readonly active: boolean;
  /** True when every track in the current list is selected. */
  readonly allSelected: boolean;
  /** True when the selection has reached `maxSelection`. */
  readonly atLimit: boolean;
  /** Selected tracks in the current `tracks()` order. */
  readonly selectedSongs: readonly ApiSong[];
  /** Selected song IDs in the current `tracks()` order. */
  readonly selectedSongIds: number[];
  readonly maxSelection: number;
  isSelected(songId: number): boolean;
  enterMode(initialSongId?: number, initialIndex?: number): void;
  toggleMode(): void;
  toggle(songId: number, index?: number): void;
  selectRange(index: number): void;
  selectAll(): void;
  /** Deselects every track but stays in selection mode, unlike `clear`. */
  selectNone(): void;
  clear(opts?: { silent?: boolean }): void;
  handleRowClick(songId: number, index: number, event: MouseEvent): boolean;
  handleCheckboxClick(songId: number, index: number, event: MouseEvent): void;
  handleKeydown(event: KeyboardEvent): boolean;
}

export function createTrackSelection(options: TrackSelectionOptions): TrackSelection {
  const maxSelection = options.maxSelection ?? MAX_TRACK_SELECTION;

  let selectedIds = $state(new Set<number>());
  let modeActive = $state(false);
  /** Where a Shift+click range starts: a song, since sorting and filtering move positions. */
  let anchorId = $state<number | null>(null);

  const selectedSongs = $derived.by(() => {
    if (selectedIds.size === 0) return [] as ApiSong[];
    const list = options.tracks();
    const result: ApiSong[] = [];
    for (const song of list) {
      if (selectedIds.has(song.id)) result.push(song);
    }
    return result;
  });

  const selectedSongIds = $derived(selectedSongs.map((song) => song.id));
  const count = $derived(selectedSongs.length);
  const active = $derived(modeActive || count > 0);

  const atLimit = $derived(count >= maxSelection);

  const allSelected = $derived.by(() => {
    const list = options.tracks();
    return list.length > 0 && count >= list.length;
  });

  // Every change below starts from `selectedSongIds`, not `selectedIds`: a track the current search
  // or filter hides is not in the count, so it must not come back into the selection later.
  function announce(nextCount: number, capped = false): void {
    liveAnnouncer.announce(
      trackSelectionAnnouncement(nextCount, capped ? maxSelection : undefined),
      { politeness: 'polite', channel: SELECTION_ANNOUNCER_CHANNEL }
    );
  }

  function isSelected(songId: number): boolean {
    return selectedIds.has(songId);
  }

  function enterMode(initialSongId?: number, initialIndex?: number): void {
    modeActive = true;
    if (initialSongId !== undefined) {
      const next = new Set(selectedSongIds);
      if (!next.has(initialSongId) && next.size < maxSelection) {
        next.add(initialSongId);
      }
      selectedIds = next;
      if (initialIndex !== undefined) anchorId = initialSongId;
      announce(next.size, next.size >= maxSelection);
    }
  }

  function toggleMode(): void {
    if (active) {
      options.onBeforeEscapeClear?.();
      clear();
    } else {
      enterMode();
    }
  }

  function toggle(songId: number, index?: number): void {
    const next = new Set(selectedSongIds);
    let capped = false;
    if (next.has(songId)) {
      next.delete(songId);
    } else if (next.size < maxSelection) {
      next.add(songId);
      capped = next.size >= maxSelection;
    } else {
      capped = true;
    }
    selectedIds = next;
    if (index !== undefined) anchorId = songId;
    if (next.size > 0) modeActive = true;
    announce(next.size, capped);
  }

  function selectRange(index: number): void {
    const list = options.tracks();
    if (list.length === 0 || index < 0 || index >= list.length) return;
    const anchorAt = anchorId === null ? -1 : list.findIndex((song) => song.id === anchorId);
    const anchor = anchorAt === -1 ? index : anchorAt;
    const start = Math.min(anchor, index);
    const end = Math.max(anchor, index);
    const next = new Set(selectedSongIds);
    let capped = false;
    for (let i = start; i <= end; i++) {
      const id = list[i].id;
      if (next.has(id)) continue;
      if (next.size >= maxSelection) {
        capped = true;
        break;
      }
      next.add(id);
    }
    selectedIds = next;
    if (anchorAt === -1) anchorId = list[index].id;
    if (next.size > 0) modeActive = true;
    announce(next.size, capped || next.size >= maxSelection);
  }

  function selectAll(): void {
    const list = options.tracks();
    if (list.length === 0) return;
    const next = new Set<number>();
    const limit = Math.min(list.length, maxSelection);
    for (let i = 0; i < limit; i++) {
      next.add(list[i].id);
    }
    selectedIds = next;
    anchorId = list[0].id;
    modeActive = true;
    announce(next.size, list.length > maxSelection);
  }

  function selectNone(): void {
    selectedIds = new Set();
    anchorId = null;
    modeActive = true;
    announce(0);
  }

  function clear(opts?: { silent?: boolean }): void {
    const hadAny = selectedIds.size > 0 || modeActive;
    selectedIds = new Set();
    modeActive = false;
    anchorId = null;
    if (hadAny && !opts?.silent) {
      announce(0);
    }
  }

  function handleRowClick(songId: number, index: number, event: MouseEvent): boolean {
    if (event.shiftKey) {
      event.preventDefault();
      clearBrowserTextSelection();
      selectRange(index);
      return true;
    }
    if (event.metaKey || event.ctrlKey) {
      event.preventDefault();
      toggle(songId, index);
      return true;
    }
    if (active) {
      event.preventDefault();
      toggle(songId, index);
      return true;
    }
    return false;
  }

  function handleCheckboxClick(songId: number, index: number, event: MouseEvent): void {
    event.stopPropagation();
    if (event.shiftKey) {
      event.preventDefault();
      clearBrowserTextSelection();
      selectRange(index);
      return;
    }
    toggle(songId, index);
  }

  function handleKeydown(event: KeyboardEvent): boolean {
    if (event.defaultPrevented || isImeKeystroke(event)) return false;
    if (isEditableEventTarget(event.target)) return false;
    if (hasOpenOverlay()) return false;

    if (
      (event.metaKey || event.ctrlKey) &&
      !event.altKey &&
      !event.shiftKey &&
      event.key.toLowerCase() === 'a'
    ) {
      if (options.tracks().length === 0) return false;
      event.preventDefault();
      selectAll();
      return true;
    }

    if (event.key === 'Escape' && active) {
      event.preventDefault();
      options.onBeforeEscapeClear?.();
      clear();
      return true;
    }

    return false;
  }

  return {
    get count() {
      return count;
    },
    get active() {
      return active;
    },
    get allSelected() {
      return allSelected;
    },
    get atLimit() {
      return atLimit;
    },
    get selectedSongs() {
      return selectedSongs;
    },
    get selectedSongIds() {
      return selectedSongIds;
    },
    maxSelection,
    isSelected,
    enterMode,
    toggleMode,
    toggle,
    selectRange,
    selectAll,
    selectNone,
    clear,
    handleRowClick,
    handleCheckboxClick,
    handleKeydown
  };
}
