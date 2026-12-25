export type DropdownMenuModule = typeof import('./index.ts');

export type MenuFocusTarget = 'first' | 'last';

const MENU_ITEM_SELECTOR =
  '[data-dropdown-menu-item]:not([data-disabled]), [role="menuitem"]:not([aria-disabled="true"]):not([data-disabled]), [role="menuitemcheckbox"]:not([aria-disabled="true"]):not([data-disabled]), [role="menuitemradio"]:not([aria-disabled="true"]):not([data-disabled])';

const OPEN_MENU_FALLBACK_SELECTOR =
  '[data-slot="dropdown-menu-content"][data-state="open"], [role="menu"]';

let cachedModule: DropdownMenuModule | null = null;

/** Returns the already-loaded `dropdown-menu` module if a menu has been opened before. */
export function getCachedDropdownMenuModule(): DropdownMenuModule | null {
  return cachedModule;
}

/** Dynamically imports the `dropdown-menu` barrel so `bits-ui` Floating UI stays out of initial route bundles. */
export async function loadDropdownMenuModule(): Promise<DropdownMenuModule> {
  if (cachedModule) return cachedModule;
  const mod = await import('./index.ts');
  cachedModule = mod;
  return mod;
}

/** Resets the cached `dropdown-menu` module (intended for unit tests). */
export function resetDropdownMenuModuleCache(): void {
  cachedModule = null;
}

/** Returns true when `el` is currently the active focused element in `doc`. */
export function isElementFocused(
  el: HTMLElement | null | undefined,
  doc: Pick<Document, 'activeElement'> | undefined = typeof document !== 'undefined'
    ? document
    : undefined
): boolean {
  return Boolean(el && doc && doc.activeElement === el);
}

/** Focuses a connected element without scrolling the viewport. */
export function focusElement(el: HTMLElement | null | undefined): boolean {
  if (!el || el.isConnected === false) return false;
  el.focus({ preventScroll: true });
  return true;
}

export type MenuTriggerKeyDownOptions = {
  open: boolean;
  onOpen: (target: MenuFocusTarget) => void;
  onCancel: () => void;
};

/**
 * Shared menu-button keyboard handler for resting and loading triggers (WCAG 2.2 G202 / G90):
 * `ArrowDown` opens and targets the first item, `ArrowUp` opens and targets the last item, and
 * `Escape` while open cancels a pending open without losing trigger focus.
 */
export function handleMenuTriggerKeyDown(
  e: KeyboardEvent,
  options: MenuTriggerKeyDownOptions
): boolean {
  if (e.defaultPrevented) return false;
  if (e.key === 'ArrowDown') {
    e.preventDefault();
    options.onOpen('first');
    return true;
  }
  if (e.key === 'ArrowUp') {
    e.preventDefault();
    options.onOpen('last');
    return true;
  }
  if (e.key === 'Escape' && options.open) {
    e.preventDefault();
    options.onCancel();
    return true;
  }
  return false;
}

/**
 * Focuses the first or last enabled menu item associated with `triggerEl` (via `aria-controls`,
 * falling back to the open menu element when `aria-controls` is absent).
 */
export function focusMenuItem(
  triggerEl: HTMLElement | null | undefined,
  target: MenuFocusTarget,
  doc: Pick<Document, 'querySelector'> | undefined = typeof document !== 'undefined'
    ? document
    : undefined
): boolean {
  if (!doc) return false;
  const contentId = triggerEl?.getAttribute?.('aria-controls');
  const escapedId = contentId
    ? typeof CSS !== 'undefined' && typeof CSS.escape === 'function'
      ? CSS.escape(contentId)
      : contentId.replace(/["\\]/g, '\\$&')
    : null;
  const menuEl = escapedId
    ? doc.querySelector<HTMLElement>(`[id="${escapedId}"]`)
    : doc.querySelector<HTMLElement>(OPEN_MENU_FALLBACK_SELECTOR);
  if (!menuEl) return false;
  const items = Array.from(menuEl.querySelectorAll<HTMLElement>(MENU_ITEM_SELECTOR));
  if (items.length === 0) return false;
  const item = target === 'last' ? items[items.length - 1] : items[0];
  return focusElement(item);
}

export type LazyMenuFocusCoordinator = {
  getPendingFocusTarget: () => MenuFocusTarget | null;
  setPendingFocusTarget: (target: MenuFocusTarget | null) => void;
  restoreTriggerFocus: (
    hadFocus: boolean,
    getTrigger: () => HTMLElement | null,
    shouldRestore: () => boolean,
    schedule: () => Promise<void>
  ) => Promise<boolean>;
  flushMenuItemFocus: (
    getTrigger: () => HTMLElement | null,
    isReadyAndOpen: () => boolean,
    schedule: () => Promise<void>,
    doc?: Pick<Document, 'querySelector'>
  ) => Promise<boolean>;
};

/**
 * Coordinates focus restoration across lazy trigger swaps (load, error, retry) and deferred
 * first/last menu-item focus once `bits-ui` mounts the open menu content.
 */
export function createLazyMenuFocusCoordinator(): LazyMenuFocusCoordinator {
  let pendingFocusTarget: MenuFocusTarget | null = null;
  let focusRunId = 0;

  return {
    getPendingFocusTarget() {
      return pendingFocusTarget;
    },

    setPendingFocusTarget(target: MenuFocusTarget | null) {
      pendingFocusTarget = target;
      if (target === null) {
        focusRunId += 1;
      }
    },

    async restoreTriggerFocus(hadFocus, getTrigger, shouldRestore, schedule) {
      if (!hadFocus) return false;
      await schedule();
      if (!shouldRestore()) return false;
      return focusElement(getTrigger());
    },

    async flushMenuItemFocus(getTrigger, isReadyAndOpen, schedule, doc) {
      const target = pendingFocusTarget;
      if (!target) return false;
      pendingFocusTarget = null;
      const runId = ++focusRunId;
      // Wait two ticks so bits-ui finishes mounting content and running its own afterTick focusFirst.
      await schedule();
      if (runId !== focusRunId || !isReadyAndOpen()) return false;
      await schedule();
      if (runId !== focusRunId || !isReadyAndOpen()) return false;
      return focusMenuItem(getTrigger(), target, doc);
    }
  };
}
