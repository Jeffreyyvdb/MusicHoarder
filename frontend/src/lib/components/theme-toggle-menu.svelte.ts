export type ThemeMode = 'light' | 'dark' | 'system';

export const THEME_OPTIONS: ReadonlyArray<{ value: ThemeMode; label: string }> = [
  { value: 'light', label: 'Light' },
  { value: 'dark', label: 'Dark' },
  { value: 'system', label: 'System' }
];

export interface ThemeMenuControllerOptions {
  getCurrentMode: () => ThemeMode | undefined;
  onSelect: (mode: ThemeMode) => void;
  focusItem?: (index: number) => void;
  focusTrigger?: () => void;
  shouldOpenAbove?: () => boolean;
  shouldAlignStart?: () => boolean;
}

/**
 * Accessible menu-button controller for the public ThemeToggle. Keeps open state, roving focus
 * index, keyboard navigation (ArrowDown/ArrowUp/Home/End/Escape/Tab), and outside-click dismissal
 * testable without requiring a full DOM dropdown library.
 */
export function createThemeMenu(options: ThemeMenuControllerOptions) {
  let open = $state(false);
  let activeIndex = $state(0);
  let openAbove = $state(false);
  let alignStart = $state(false);

  const count = THEME_OPTIONS.length;

  function currentModeIndex(): number {
    const current = options.getCurrentMode();
    const idx = THEME_OPTIONS.findIndex((opt) => opt.value === current);
    return idx >= 0 ? idx : 0;
  }

  function openMenu(initialIndex = currentModeIndex()): void {
    const normalized = ((initialIndex % count) + count) % count;
    openAbove = options.shouldOpenAbove?.() ?? false;
    alignStart = options.shouldAlignStart?.() ?? false;
    activeIndex = normalized;
    open = true;
    options.focusItem?.(normalized);
  }

  function closeMenu(restoreFocus = false): void {
    if (!open) return;
    open = false;
    if (restoreFocus) {
      options.focusTrigger?.();
    }
  }

  function toggle(): void {
    if (open) {
      closeMenu(false);
    } else {
      openMenu();
    }
  }

  function select(value: ThemeMode): void {
    options.onSelect(value);
    closeMenu(true);
  }

  function moveFocus(nextIndex: number): void {
    const normalized = ((nextIndex % count) + count) % count;
    activeIndex = normalized;
    options.focusItem?.(normalized);
  }

  function handleTriggerKeydown(event: Pick<KeyboardEvent, 'key' | 'preventDefault'>): void {
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      openMenu(0);
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      openMenu(count - 1);
    } else if (event.key === 'Escape' && open) {
      event.preventDefault();
      closeMenu(true);
    }
  }

  function handleMenuKeydown(event: Pick<KeyboardEvent, 'key' | 'preventDefault'>): void {
    if (!open) return;
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        moveFocus(activeIndex + 1);
        break;
      case 'ArrowUp':
        event.preventDefault();
        moveFocus(activeIndex - 1);
        break;
      case 'Home':
        event.preventDefault();
        moveFocus(0);
        break;
      case 'End':
        event.preventDefault();
        moveFocus(count - 1);
        break;
      case 'Escape':
        event.preventDefault();
        closeMenu(true);
        break;
      case 'Tab':
        closeMenu(false);
        break;
    }
  }

  function handleOutsidePointerDown(isInside: boolean): void {
    if (open && !isInside) {
      closeMenu(false);
    }
  }

  return {
    get open() {
      return open;
    },
    get activeIndex() {
      return activeIndex;
    },
    get openAbove() {
      return openAbove;
    },
    get alignStart() {
      return alignStart;
    },
    openMenu,
    closeMenu,
    toggle,
    select,
    handleTriggerKeydown,
    handleMenuKeydown,
    handleOutsidePointerDown
  };
}
