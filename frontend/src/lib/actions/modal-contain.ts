/**
 * In-place modal containment for overlays that must stay mounted in their existing DOM position
 * (e.g. fullscreen video, where portaling would remount `<video>` and interrupt playback).
 *
 * While active:
 * 1. Moves focus inside `node` (if not already contained) BEFORE hiding siblings, because Chrome
 *    refuses `aria-hidden="true"` on an element whose descendant holds focus.
 * 2. Marks every non-ancestor sibling subtree up to `document.body` (excluding Sonner toast
 *    containers) as `inert` and `aria-hidden="true"`, recording only attributes newly added or
 *    changed so pre-existing holds (such as `SongDetailHost`'s `holdAppInert()`) are never cleared
 *    on cleanup.
 * 3. Traps `Tab` / `Shift+Tab` across visible focusable descendants and redirects stray `focusin`
 *    events back inside `node`.
 */

import type { ActionReturn } from 'svelte/action';

export const FOCUSABLE_SELECTOR = ['button', '[href]', 'input', 'select', 'textarea', '[tabindex]']
  .map((tag) => `${tag}:not([disabled]):not([tabindex="-1"])`)
  .join(', ');

const SKIP_TAGS = new Set(['SCRIPT', 'STYLE', 'TEMPLATE', 'LINK', 'META']);
const TOAST_SELECTOR = '[data-sonner-toaster]';

function isToastSubtree(el: Element): boolean {
  return el.matches(TOAST_SELECTOR) || el.querySelector(TOAST_SELECTOR) !== null;
}

function isVisibleFocusable(el: HTMLElement): boolean {
  if (!el.matches(FOCUSABLE_SELECTOR)) return false;
  if (el.closest('[aria-hidden="true"], [inert]') !== null) return false;
  if (typeof getComputedStyle === 'function') {
    const style = getComputedStyle(el);
    if (style.display === 'none' || style.visibility === 'hidden') return false;
  }
  if (typeof el.getClientRects === 'function' && el.getClientRects().length === 0) {
    return false;
  }
  return true;
}

/** Returns visible, keyboard-focusable descendants of `container` in DOM order. */
export function getFocusableElements(container: HTMLElement): HTMLElement[] {
  const candidates = container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR);
  const result: HTMLElement[] = [];
  for (const el of candidates) {
    if (isVisibleFocusable(el)) result.push(el);
  }
  return result;
}

function focusFirstInside(container: HTMLElement): boolean {
  for (const el of getFocusableElements(container)) {
    el.focus({ preventScroll: true });
    if (document.activeElement === el) return true;
  }
  container.focus({ preventScroll: true });
  return document.activeElement === container;
}

export function modalContain(node: HTMLElement, active = false): ActionReturn<boolean> {
  let isActive = false;
  let addedTabIndex = false;
  const addedInert: Element[] = [];
  const modifiedAriaHidden: Array<{ el: Element; prev: string | null }> = [];

  function onKeyDown(event: KeyboardEvent) {
    if (event.key !== 'Tab') return;
    const focusables = getFocusableElements(node);
    if (focusables.length === 0) {
      event.preventDefault();
      node.focus({ preventScroll: true });
      return;
    }

    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    const current = document.activeElement as HTMLElement | null;

    if (!current || !node.contains(current)) {
      event.preventDefault();
      (event.shiftKey ? last : first).focus({ preventScroll: true });
      return;
    }

    if (event.shiftKey) {
      if (current === first || current === node) {
        event.preventDefault();
        last.focus({ preventScroll: true });
      }
    } else if (current === last) {
      event.preventDefault();
      first.focus({ preventScroll: true });
    }
  }

  function onFocusIn(event: FocusEvent) {
    const target = event.target;
    if (!(target instanceof Element)) return;
    if (node.contains(target)) return;
    if (target.closest(TOAST_SELECTOR) !== null) return;
    focusFirstInside(node);
  }

  function activate() {
    if (isActive || typeof document === 'undefined') return;
    isActive = true;

    if (!node.hasAttribute('tabindex')) {
      node.setAttribute('tabindex', '-1');
      addedTabIndex = true;
    }

    // Move focus into the dialog before marking siblings aria-hidden/inert.
    const current = document.activeElement;
    if (!current || !node.contains(current)) {
      focusFirstInside(node);
    }

    // Mark non-ancestor sibling subtrees up to document.body as inert + aria-hidden.
    let child: Element | null = node;
    let parent: Element | null = node.parentElement;
    while (parent) {
      for (const sibling of parent.children) {
        if (sibling === child) continue;
        if (SKIP_TAGS.has(sibling.tagName)) continue;
        if (isToastSubtree(sibling)) continue;

        if (!sibling.hasAttribute('inert')) {
          sibling.setAttribute('inert', '');
          addedInert.push(sibling);
        }
        if (sibling.getAttribute('aria-hidden') !== 'true') {
          modifiedAriaHidden.push({
            el: sibling,
            prev: sibling.getAttribute('aria-hidden')
          });
          sibling.setAttribute('aria-hidden', 'true');
        }
      }
      if (parent === document.body) break;
      child = parent;
      parent = parent.parentElement;
    }

    document.addEventListener('keydown', onKeyDown, true);
    document.addEventListener('focusin', onFocusIn, true);
  }

  function deactivate() {
    if (!isActive || typeof document === 'undefined') return;
    isActive = false;

    document.removeEventListener('keydown', onKeyDown, true);
    document.removeEventListener('focusin', onFocusIn, true);

    for (const el of addedInert) {
      el.removeAttribute('inert');
    }
    addedInert.length = 0;

    for (const { el, prev } of modifiedAriaHidden) {
      if (prev === null) el.removeAttribute('aria-hidden');
      else el.setAttribute('aria-hidden', prev);
    }
    modifiedAriaHidden.length = 0;

    if (addedTabIndex) {
      node.removeAttribute('tabindex');
      addedTabIndex = false;
    }
  }

  if (active) activate();

  return {
    update(nextActive: boolean) {
      if (nextActive) activate();
      else deactivate();
    },
    destroy() {
      deactivate();
    }
  };
}
