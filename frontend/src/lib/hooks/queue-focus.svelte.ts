import { tick } from 'svelte';

export type QueueFocusOptions = {
  /** Returns the queue's root container element used for containment checks and DOM queries. */
  container: () => HTMLElement | null;
  /** Optional ordered list of item keys for computing the active item's index. */
  items?: () => readonly (string | number)[];
  /** Optional fallback element when no active control, next item, or empty heading is available. */
  fallback?: () => HTMLElement | null;
};

export type QueueFocusCaptureOptions = {
  /** Key of the item being acted on (matches `[data-queue-item]` or `items()`). */
  itemKey?: string | number | null;
  /** Explicit index of the active item in the queue list. */
  index?: number;
  /** Value of `[data-queue-focus]` to match on the next item or swapped control. */
  control?: string | null;
  /** Optional fallback element or getter for this specific action. */
  fallback?: HTMLElement | null | (() => HTMLElement | null);
  /**
   * Treat focus as belonging to this queue even when `document.activeElement` is currently
   * outside the container (e.g. inside a portalled confirmation dialog whose trigger lived here).
   */
  force?: boolean;
};

export type QueueFocusRestoreOptions = {
  /** Optional fallback element or getter checked before `[data-queue-empty]` / `[data-queue-fallback]`. */
  fallback?: HTMLElement | null | (() => HTMLElement | null);
  /** Optional `[data-queue-focus]` value to prefer when matching a swapped or next control. */
  preferControl?: string | null;
};

type CapturedSnapshot = {
  activeElement: HTMLElement | null;
  itemKey: string | number | null;
  index: number;
  control: string | null;
  fallback: HTMLElement | null | (() => HTMLElement | null);
  forced: boolean;
};

const QUEUE_ROOT_SELECTOR = '[data-queue-root]';
const QUEUE_ITEM_SELECTOR = '[data-queue-item]';
const QUEUE_FOCUS_SELECTOR = '[data-queue-focus]';
const QUEUE_DETAIL_HEADING_SELECTOR = '[data-queue-detail-heading]';
const QUEUE_EMPTY_SELECTOR = '[data-queue-empty]';
const QUEUE_FALLBACK_SELECTOR = '[data-queue-fallback]';

function isHTMLElementLike(node: unknown): node is HTMLElement {
  return (
    node != null && typeof node === 'object' && typeof (node as HTMLElement).focus === 'function'
  );
}

function isFocusableEnabled(el: HTMLElement | null | undefined): el is HTMLElement {
  if (!isHTMLElementLike(el)) return false;
  if ('isConnected' in el && !el.isConnected) return false;
  if ('disabled' in el && Boolean((el as HTMLButtonElement).disabled)) return false;
  if (typeof el.getAttribute === 'function') {
    if (el.getAttribute('disabled') != null) return false;
    if (el.getAttribute('aria-hidden') === 'true') return false;
  }
  if ('hidden' in el && Boolean(el.hidden)) return false;
  return true;
}

function belongsToRoot(el: HTMLElement, container: HTMLElement): boolean {
  if (typeof el.closest !== 'function') return true;
  const closestRoot = el.closest(QUEUE_ROOT_SELECTOR);
  return closestRoot == null || closestRoot === container;
}

function queryScopedAll(container: HTMLElement, selector: string): HTMLElement[] {
  if (typeof container.querySelectorAll !== 'function') return [];
  const matches = Array.from(container.querySelectorAll<HTMLElement>(selector));
  return matches.filter((el) => belongsToRoot(el, container));
}

function queryScopedFirst(container: HTMLElement, selector: string): HTMLElement | null {
  for (const el of queryScopedAll(container, selector)) {
    if (isFocusableEnabled(el)) return el;
  }
  return null;
}

function escapeAttrValue(value: string): string {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return CSS.escape(value);
  }
  return value.replaceAll('\\', '\\\\').replaceAll('"', '\\"');
}

function resolveFallback(
  target: HTMLElement | null | (() => HTMLElement | null) | undefined
): HTMLElement | null {
  if (!target) return null;
  return typeof target === 'function' ? target() : target;
}

function nextFrame(): Promise<void> {
  if (typeof requestAnimationFrame === 'function') {
    return new Promise((resolve) => {
      requestAnimationFrame(() => resolve());
    });
  }
  return Promise.resolve();
}

function findControlInItem(itemEl: HTMLElement, control: string | null): HTMLElement | null {
  if (control && typeof itemEl.querySelector === 'function') {
    const exact = itemEl.querySelector<HTMLElement>(
      `[data-queue-focus="${escapeAttrValue(control)}"]`
    );
    if (isFocusableEnabled(exact)) return exact;
  }
  if (
    typeof itemEl.getAttribute === 'function' &&
    itemEl.getAttribute('data-queue-focus') != null &&
    isFocusableEnabled(itemEl)
  ) {
    return itemEl;
  }
  if (typeof itemEl.querySelectorAll === 'function') {
    for (const el of Array.from(itemEl.querySelectorAll<HTMLElement>(QUEUE_FOCUS_SELECTOR))) {
      if (isFocusableEnabled(el)) return el;
    }
  }
  return isFocusableEnabled(itemEl) &&
    typeof itemEl.getAttribute === 'function' &&
    itemEl.getAttribute('tabindex') != null
    ? itemEl
    : null;
}

/**
 * Preserves and restores keyboard focus across asynchronous queue actions in accordance with
 * WCAG 2.2 SC 2.4.3 (Focus Order) and Technique G59.
 *
 * Call `capture()` before an async action starts and `restore()` in `finally` after state updates
 * finish. Focus is only moved when it lived inside the queue container before the action (matching
 * `SidebarState.restoreFocusIfContained`), and never hijacked if the user tabbed elsewhere in flight.
 */
export class QueueFocus {
  #opts: QueueFocusOptions;
  #snapshot: CapturedSnapshot | null = null;

  constructor(opts: QueueFocusOptions) {
    this.#opts = opts;
  }

  /**
   * Checks whether `document.activeElement` is inside the queue container and records the active
   * element, item key, list index, control token, and optional fallback target.
   */
  capture(opts: QueueFocusCaptureOptions = {}): boolean {
    if (typeof document === 'undefined') {
      this.#snapshot = null;
      return false;
    }

    const container = this.#opts.container();
    const rawActive = document.activeElement;
    const active = isHTMLElementLike(rawActive) ? rawActive : null;

    // Containment guard matching SidebarState.restoreFocusIfContained: only capture when focus
    // is inside this queue (unless explicitly forced for a portalled confirmation dialog).
    const contained =
      opts.force === true ||
      Boolean(
        container && active && container.contains(active) && belongsToRoot(active, container)
      );

    if (!contained) {
      this.#snapshot = null;
      return false;
    }

    const activeItemEl =
      !opts.force && active && typeof active.closest === 'function'
        ? active.closest<HTMLElement>(QUEUE_ITEM_SELECTOR)
        : null;

    const itemKey =
      opts.itemKey ??
      (activeItemEl && typeof activeItemEl.getAttribute === 'function'
        ? activeItemEl.getAttribute('data-queue-item')
        : null);

    let index = opts.index ?? -1;
    if (index < 0 && itemKey != null && this.#opts.items) {
      const keyStr = String(itemKey);
      index = this.#opts.items().findIndex((k) => String(k) === keyStr);
    }
    if (index < 0 && container) {
      const itemEls = queryScopedAll(container, QUEUE_ITEM_SELECTOR);
      if (activeItemEl) {
        index = itemEls.indexOf(activeItemEl);
      } else if (itemKey != null) {
        const keyStr = String(itemKey);
        index = itemEls.findIndex(
          (el) =>
            typeof el.getAttribute === 'function' && el.getAttribute('data-queue-item') === keyStr
        );
      }
    }

    const control =
      opts.control ??
      (!opts.force && active && typeof active.getAttribute === 'function'
        ? (active.getAttribute('data-queue-focus') ??
          (typeof active.closest === 'function'
            ? (active
                .closest<HTMLElement>(QUEUE_FOCUS_SELECTOR)
                ?.getAttribute('data-queue-focus') ?? null)
            : null))
        : null);

    this.#snapshot = {
      activeElement: opts.force ? null : active,
      itemKey,
      index,
      control,
      fallback: opts.fallback ?? null,
      forced: opts.force === true
    };
    return true;
  }

  /**
   * Waits for Svelte DOM updates (`tick()`) and the next animation frame (matching
   * `NowPlayingQueue`), then restores focus in Technique G59 order:
   * 1. Keep focus on the active element if still connected and enabled.
   * 2. Focus the matching `[data-queue-focus]` control in the next item at the same index,
   *    or the previous index if the last item unmounted.
   * 3. Focus the swapped control or detail heading when a local button unmounts.
   * 4. Focus the fallback target, empty-state heading (`[data-queue-empty]`), or toolbar Refresh
   *    button (`[data-queue-fallback]`).
   */
  async restore(overrides: QueueFocusRestoreOptions = {}): Promise<boolean> {
    const snapshot = this.#snapshot;
    this.#snapshot = null;
    if (!snapshot || typeof document === 'undefined') return false;

    await tick();
    await nextFrame();

    const container = this.#opts.container();
    if (!container) return false;

    // If the user intentionally tabbed to another control outside the queue while the request
    // ran, respect their focus instead of pulling it back.
    const currentActive = document.activeElement;
    if (
      !snapshot.forced &&
      isHTMLElementLike(currentActive) &&
      currentActive !== document.body &&
      currentActive !== document.documentElement &&
      !container.contains(currentActive)
    ) {
      return false;
    }

    // 1. Keep focus on the active element if it remains connected and enabled.
    const active = snapshot.activeElement;
    if (isFocusableEnabled(active) && container.contains(active)) {
      if (document.activeElement !== active) {
        active.focus();
      }
      return true;
    }

    const preferredControl = overrides.preferControl ?? snapshot.control;

    // 2. Focus the matching [data-queue-focus] control in the next item at the same index,
    //    or at the previous index if the last item unmounted.
    const itemEls = queryScopedAll(container, QUEUE_ITEM_SELECTOR);
    if (itemEls.length > 0 && (snapshot.index >= 0 || snapshot.forced)) {
      const targetIndex = snapshot.index >= 0 ? Math.min(snapshot.index, itemEls.length - 1) : 0;
      const targetControl = findControlInItem(itemEls[targetIndex], preferredControl);
      if (targetControl) {
        targetControl.focus();
        return true;
      }
    }

    // 3. Focus the swapped control or detail heading when a local button unmounts.
    if (preferredControl) {
      const swapped = queryScopedFirst(
        container,
        `[data-queue-focus="${escapeAttrValue(preferredControl)}"]`
      );
      if (swapped) {
        swapped.focus();
        return true;
      }
    }

    const detailHeading = queryScopedFirst(container, QUEUE_DETAIL_HEADING_SELECTOR);
    if (detailHeading) {
      detailHeading.focus();
      return true;
    }

    // 4. Focus the explicit fallback, empty-state heading, or toolbar Refresh button.
    const candidates = [
      resolveFallback(overrides.fallback),
      resolveFallback(snapshot.fallback),
      resolveFallback(this.#opts.fallback),
      queryScopedFirst(container, QUEUE_EMPTY_SELECTOR),
      queryScopedFirst(container, QUEUE_FALLBACK_SELECTOR)
    ];

    for (const candidate of candidates) {
      if (isFocusableEnabled(candidate)) {
        candidate.focus();
        return true;
      }
    }

    return false;
  }
}
