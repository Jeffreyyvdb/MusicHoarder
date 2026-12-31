import { tick } from 'svelte';

/** A DOM container (or minimal test double) that can report whether it contains a node. */
export type FocusContainer = Pick<Node, 'contains'> | null | undefined;

/** Either a direct element reference or a lazy resolver evaluated after Svelte `tick()`. */
export type FocusTargetCandidate =
  | HTMLElement
  | null
  | undefined
  | (() => HTMLElement | null | undefined);

export type FocusHandoff = {
  /** Whether `document.activeElement` lived inside the container(s) at capture time. */
  readonly hadFocus: boolean;
  /**
   * Returns `true` when focus was captured inside the container(s) and has not since moved to
   * another connected element outside them (for example, a user tabbing away during an async
   * request).
   */
  shouldMove(): boolean;
  /**
   * Waits for Svelte's `tick()`, re-verifies eligibility, and moves focus to the first eligible
   * candidate using `{ preventScroll: true }`.
   */
  moveAfterTick(candidates: Iterable<FocusTargetCandidate>): Promise<HTMLElement | null>;
};

function isContainerList(
  containers: FocusContainer | readonly FocusContainer[]
): containers is readonly FocusContainer[] {
  return Array.isArray(containers);
}

function normalizeContainers(
  containers: FocusContainer | readonly FocusContainer[]
): readonly FocusContainer[] {
  return isContainerList(containers) ? containers : [containers];
}

function isContainedInAny(containers: readonly FocusContainer[], node: Node | null): boolean {
  if (!node) return false;
  for (const container of containers) {
    if (container?.contains(node)) return true;
  }
  return false;
}

/**
 * Returns `true` when `document.activeElement` currently resides within any of `containers`.
 * Safe to call during SSR (`typeof document === 'undefined'`).
 */
export function hasFocusWithin(containers: FocusContainer | readonly FocusContainer[]): boolean {
  if (typeof document === 'undefined') return false;
  return isContainedInAny(normalizeContainers(containers), document.activeElement);
}

/**
 * Returns `true` when `el` is connected, visible/exposed to assistive tech, enabled, and able to
 * receive programmatic focus (including `tabindex="-1"` headings that are not `aria-hidden`).
 */
export function isFocusableTarget(el: HTMLElement | null | undefined): el is HTMLElement {
  if (!el || !el.isConnected || typeof el.focus !== 'function') return false;
  if (el.hidden || el.hasAttribute?.('hidden')) return false;
  if (el.getAttribute?.('aria-hidden') === 'true') return false;
  if ('inert' in el && Boolean((el as HTMLElement & { inert?: boolean }).inert)) return false;
  if (el.closest?.('[hidden], [aria-hidden="true"], [inert]')) return false;
  if ('disabled' in el && Boolean((el as HTMLButtonElement).disabled)) return false;
  if (el.hasAttribute?.('disabled') || el.getAttribute?.('aria-disabled') === 'true') return false;

  if (
    typeof getComputedStyle === 'function' &&
    typeof Element !== 'undefined' &&
    el instanceof Element
  ) {
    const style = getComputedStyle(el);
    if (style.display === 'none' || style.visibility === 'hidden') return false;
  }

  return true;
}

/**
 * Evaluates `candidates` in order and returns the first element that passes `isFocusableTarget`.
 */
export function resolveFocusTarget(candidates: Iterable<FocusTargetCandidate>): HTMLElement | null {
  for (const candidate of candidates) {
    const el = typeof candidate === 'function' ? candidate() : candidate;
    if (isFocusableTarget(el)) return el;
  }
  return null;
}

/** Selector for the primary `<main>` landmark anchor in `AppShellV2`. */
export const MAIN_CONTENT_SELECTOR = '#mh-content';

const MENU_CONTAINER_SELECTOR =
  '[data-slot="dropdown-menu-content"], [data-slot="bottom-sheet-content"], [role="menu"]';

/**
 * Returns the closest open portaled menu or action-sheet container holding `document.activeElement`,
 * or `null` when focus is not inside one (or during SSR). Include this in `containers` when a
 * destructive action is invoked from a portaled row menu so focus capture sees the active menu item.
 */
export function activeMenuContainer(): HTMLElement | null {
  if (typeof document === 'undefined') return null;
  const active = document.activeElement;
  if (!active || typeof (active as Element).closest !== 'function') return null;
  return (active as Element).closest<HTMLElement>(MENU_CONTAINER_SELECTOR);
}

const ALERT_DIALOG_SELECTOR = '[data-slot="alert-dialog-content"], [role="alertdialog"]';

/**
 * Returns the closest open portaled AlertDialog container holding `document.activeElement`,
 * or `null` when focus is not inside one (or during SSR).
 */
export function activeAlertDialog(): HTMLElement | null {
  if (typeof document === 'undefined') return null;
  const active = document.activeElement;
  if (!active || typeof (active as Element).closest !== 'function') return null;
  return (active as Element).closest<HTMLElement>(ALERT_DIALOG_SELECTOR);
}

/**
 * Captures whether keyboard focus currently lives inside `containers` before a state transition
 * that may unmount them. Call `moveAfterTick(...)` after triggering the state change to hand focus
 * to a connected replacement control without hijacking focus if the user moved elsewhere.
 */
export function captureFocusHandoff(
  containers: FocusContainer | readonly FocusContainer[]
): FocusHandoff {
  const list = normalizeContainers(containers);
  const hadFocus = hasFocusWithin(list);

  function shouldMove(): boolean {
    if (!hadFocus || typeof document === 'undefined') return false;
    const active = document.activeElement;
    if (!active || active === document.body || active === document.documentElement) return true;
    if ('isConnected' in active && !active.isConnected) return true;
    return isContainedInAny(list, active);
  }

  async function moveAfterTick(
    candidates: Iterable<FocusTargetCandidate>
  ): Promise<HTMLElement | null> {
    if (!shouldMove()) return null;
    await tick();
    if (!shouldMove()) return null;
    const target = resolveFocusTarget(candidates);
    if (!target) return null;
    target.focus({ preventScroll: true });
    return target;
  }

  return { hadFocus, shouldMove, moveAfterTick };
}

export type ListRemovalHandoffOptions<K> = {
  /** Container(s) that may currently hold focus for the row being removed (e.g. list + open menu). */
  containers: FocusContainer | readonly FocusContainer[];
  /** Ordered item keys before the removal occurs. */
  keys: readonly K[];
  /** Index of the item being removed within `keys`. */
  removedIndex: number;
  /**
   * Resolves the focusable element for a remaining sibling item key after Svelte `tick()`.
   * Evaluated for the next sibling (`keys[removedIndex + 1]`) first, then the previous sibling
   * (`keys[removedIndex - 1]`).
   */
  resolveItem: (key: K) => HTMLElement | null | undefined;
  /** Ordered fallback targets when no sibling item can be focused (e.g. empty list). */
  fallbacks?: readonly FocusTargetCandidate[];
};

export type ListRemovalHandoff = FocusHandoff & {
  /**
   * Waits for Svelte's `tick()`, re-verifies focus eligibility, and moves focus to the next
   * sibling item, then the previous sibling item, then `fallbacks` in order.
   */
  complete(): Promise<HTMLElement | null>;
};

/**
 * Captures focus before removing an item from a list and prepares a post-`tick()` handoff to the
 * next sibling row, then the previous sibling row, then section fallbacks (WCAG 2.2 SC 2.4.3).
 */
export function captureListRemovalHandoff<K>(
  options: ListRemovalHandoffOptions<K>
): ListRemovalHandoff {
  const handoff = captureFocusHandoff(options.containers);
  const inBounds = options.removedIndex >= 0 && options.removedIndex < options.keys.length;
  const nextKey = inBounds ? options.keys[options.removedIndex + 1] : undefined;
  const previousKey = inBounds ? options.keys[options.removedIndex - 1] : undefined;

  function complete(): Promise<HTMLElement | null> {
    const candidates: FocusTargetCandidate[] = [];
    if (nextKey !== undefined) {
      candidates.push(() => options.resolveItem(nextKey));
    }
    if (previousKey !== undefined) {
      candidates.push(() => options.resolveItem(previousKey));
    }
    if (options.fallbacks) {
      candidates.push(...options.fallbacks);
    }
    return handoff.moveAfterTick(candidates);
  }

  return {
    ...handoff,
    complete
  };
}

export type BannerDismissHandoffOptions = {
  /** The dismissible banner, preview bar, or tip card container(s). */
  containers: FocusContainer | readonly FocusContainer[];
  /** Ordered fallback candidates to focus after the banner unmounts. */
  fallbacks?: readonly FocusTargetCandidate[];
  /**
   * Whether to append `#mh-content` as the final fallback candidate. Defaults to `true` for
   * page-level banners; set to `false` inside sheets or dialogs so focus stays within the active
   * modal surface.
   */
  fallbackToMain?: boolean;
};

export type BannerDismissHandoff = FocusHandoff & {
  /**
   * Waits for Svelte's `tick()`, re-verifies focus eligibility, and moves focus to the first
   * eligible fallback candidate (appending `#mh-content` when `fallbackToMain` is `true`).
   */
  complete(): Promise<HTMLElement | null>;
};

function mainContentCandidate(): HTMLElement | null {
  return typeof document !== 'undefined'
    ? document.querySelector<HTMLElement>(MAIN_CONTENT_SELECTOR)
    : null;
}

/**
 * Captures focus inside a dismissible banner, preview bar, or tip card before unmounting it and
 * hands focus to ordered fallback candidates (defaulting to `#mh-content` for page-level banners).
 */
export function captureBannerDismissHandoff(
  options: BannerDismissHandoffOptions
): BannerDismissHandoff {
  const handoff = captureFocusHandoff(options.containers);
  const fallbackToMain = options.fallbackToMain ?? true;

  function complete(): Promise<HTMLElement | null> {
    const candidates: FocusTargetCandidate[] = [...(options.fallbacks ?? [])];
    if (fallbackToMain) {
      candidates.push(mainContentCandidate);
    }
    return handoff.moveAfterTick(candidates);
  }

  return {
    ...handoff,
    complete
  };
}

export type FilterRemovalHandoffOptions<K = string> = {
  /** Container(s) for the filter strip or clear control holding focus before removal. */
  containers: FocusContainer | readonly FocusContainer[];
  /**
   * Ordered active filter chip keys before a single-chip removal. Omit (along with `removedKey`
   * and `resolveChip`) when clearing the entire filter strip or unmounting a standalone Clear
   * button.
   */
  keys?: readonly K[];
  /** Key of the single filter chip being removed from `keys`. */
  removedKey?: K;
  /** Resolves the focusable element for a remaining sibling chip key after Svelte `tick()`. */
  resolveChip?: (key: K) => HTMLElement | null | undefined;
  /** Ordered fallback targets when no sibling chip is eligible (e.g. Clear or toolbar trigger). */
  fallbacks?: readonly FocusTargetCandidate[];
  /**
   * Whether to append `#mh-content` as the final fallback candidate. Defaults to `true`.
   */
  fallbackToMain?: boolean;
};

export type FilterRemovalHandoff = FocusHandoff & {
  /**
   * Optionally awaits an in-flight async transition (such as `replaceUrl`), waits for Svelte's
   * `tick()`, re-verifies focus eligibility, and moves focus to the next/previous remaining chip,
   * then `fallbacks` in order, then `#mh-content` (when `fallbackToMain` is `true`).
   */
  complete(pending?: Promise<unknown>): Promise<HTMLElement | null>;
};

/**
 * Captures focus inside a removable filter strip or Clear button before updating filter state and
 * hands focus to the next/previous remaining chip (for single-chip removal) or ordered toolbar
 * fallbacks (for full-strip clear), defaulting to `#mh-content` (WCAG 2.2 SC 2.4.3).
 */
export function captureFilterRemovalHandoff<K = string>(
  options: FilterRemovalHandoffOptions<K>
): FilterRemovalHandoff {
  const fallbackToMain = options.fallbackToMain ?? true;
  const { keys, removedKey, resolveChip } = options;
  const baseHandoff =
    keys !== undefined && removedKey !== undefined && resolveChip !== undefined
      ? captureListRemovalHandoff({
          containers: options.containers,
          keys,
          removedIndex: keys.indexOf(removedKey),
          resolveItem: resolveChip,
          fallbacks: fallbackToMain
            ? [...(options.fallbacks ?? []), mainContentCandidate]
            : options.fallbacks
        })
      : captureBannerDismissHandoff({
          containers: options.containers,
          fallbacks: options.fallbacks,
          fallbackToMain
        });

  async function complete(pending?: Promise<unknown>): Promise<HTMLElement | null> {
    if (!baseHandoff.hadFocus) return null;
    if (pending) {
      try {
        await pending;
      } catch {
        // Still attempt focus restoration if the transition detached the focused control.
      }
    }
    return baseHandoff.complete();
  }

  return {
    ...baseHandoff,
    complete
  };
}
