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
   * candidate using `{ preventScroll: true }` by default.
   */
  moveAfterTick(
    candidates: Iterable<FocusTargetCandidate>,
    options?: FocusOptions
  ): Promise<HTMLElement | null>;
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

const DEFAULT_FOCUS_OPTIONS: FocusOptions = { preventScroll: true };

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
    candidates: Iterable<FocusTargetCandidate>,
    options?: FocusOptions
  ): Promise<HTMLElement | null> {
    if (!shouldMove()) return null;
    await tick();
    if (!shouldMove()) return null;
    const target = resolveFocusTarget(candidates);
    if (!target) return null;
    target.focus(options ?? DEFAULT_FOCUS_OPTIONS);
    return target;
  }

  return { hadFocus, shouldMove, moveAfterTick };
}
