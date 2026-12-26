import { captureFocusHandoff, type FocusContainer } from '#lib/focus-handoff.ts';

export const BULK_BAR_STICKY_PAD_PROPERTY = '--mh-sticky-bar-pad';
export const BULK_BAR_CONTENT_ROOT_SELECTOR = '[data-mh-content]';

/** Formats the measured toolbar height plus vertical gap and focus-ring buffer. */
export function formatStickyBarPad(heightPx: number): string {
  return `calc(${Math.round(heightPx)}px + 1rem + 8px)`;
}

/**
 * Observes `barEl` via `ResizeObserver` and writes `--mh-sticky-bar-pad` onto the closest
 * `[data-mh-content]` ancestor so sibling vertical scrollports reserve clearance above the
 * floating toolbar. Returns a cleanup that disconnects the observer and removes the property.
 */
export function observeBulkBarStickyPad(barEl: HTMLElement | null | undefined): () => void {
  if (!barEl || typeof ResizeObserver === 'undefined') {
    return () => {};
  }

  const contentRoot = barEl.closest<HTMLElement>(BULK_BAR_CONTENT_ROOT_SELECTOR);
  if (!contentRoot) {
    return () => {};
  }

  let lastApplied: string | null = null;

  const applyHeight = (rawHeight: number): void => {
    const height = Math.round(rawHeight);
    if (height > 0) {
      const next = formatStickyBarPad(height);
      if (next !== lastApplied) {
        contentRoot.style.setProperty(BULK_BAR_STICKY_PAD_PROPERTY, next);
        lastApplied = next;
      }
    } else if (lastApplied !== null) {
      contentRoot.style.removeProperty(BULK_BAR_STICKY_PAD_PROPERTY);
      lastApplied = null;
    }
  };

  const ro = new ResizeObserver(([entry]) => {
    if (!entry) return;
    const height = entry.borderBoxSize?.[0]?.blockSize ?? entry.contentRect?.height ?? 0;
    applyHeight(height);
  });
  ro.observe(barEl);

  return () => {
    ro.disconnect();
    contentRoot.style.removeProperty(BULK_BAR_STICKY_PAD_PROPERTY);
  };
}

export interface SelectAllFocusHandoffOptions {
  /** Container holding the Select all button (e.g. the button itself or the toolbar). */
  container: FocusContainer;
  /** Runs the selection state transition that may unmount the Select all button. */
  selectAll: () => void;
  /** Resolves the replacement Clear button after Svelte `tick()`. */
  getClearButton: () => HTMLElement | null | undefined;
  /** Resolves the Select all button if it remained mounted after `tick()`. */
  getSelectAllButton?: () => HTMLElement | null | undefined;
  /** Fallback dismiss button inside the toolbar if Clear is unavailable. */
  getDismissButton: () => HTMLElement | null | undefined;
}

/**
 * Captures keyboard focus before `selectAll()` runs and hands it to the replacement Clear button
 * (falling back to the Select all button if still mounted, or the toolbar dismiss button).
 */
export function selectAllWithFocusHandoff(
  options: SelectAllFocusHandoffOptions
): Promise<HTMLElement | null> {
  const handoff = captureFocusHandoff(options.container);
  options.selectAll();
  return handoff.moveAfterTick([
    options.getClearButton,
    ...(options.getSelectAllButton ? [options.getSelectAllButton] : []),
    options.getDismissButton
  ]);
}
