import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import ThemeToggle from '#lib/components/ThemeToggle.svelte';
import { createThemeMenu, type ThemeMode } from '#lib/components/theme-toggle-menu.svelte.ts';

function fakeKeyEvent(key: string) {
  return { key, preventDefault: vi.fn() };
}

describe('ThemeToggle SSR semantics', () => {
  it('renders a native menu-button trigger with required ARIA attributes and no bits-ui wrappers', () => {
    const { body } = render(ThemeToggle, {
      props: { class: 'hidden md:inline-flex pointer-coarse:size-11' }
    });

    const buttonMatch = body.match(/<button\b[^>]*>/);
    expect(buttonMatch).not.toBeNull();
    const buttonTag = buttonMatch![0];

    expect(buttonTag).toContain('type="button"');
    expect(buttonTag).toContain('aria-label="Change theme"');
    expect(buttonTag).toContain('title="Change theme"');
    expect(buttonTag).toContain('aria-haspopup="menu"');
    expect(buttonTag).toContain('aria-expanded="false"');
    expect(body).not.toContain('data-dropdown-menu');
  });
});

describe('createThemeMenu interactions and keyboard navigation', () => {
  let currentMode: ThemeMode;
  let onSelect: ReturnType<typeof vi.fn<(mode: ThemeMode) => void>>;
  let focusItem: ReturnType<typeof vi.fn<(index: number) => void>>;
  let focusTrigger: ReturnType<typeof vi.fn<() => void>>;

  beforeEach(() => {
    currentMode = 'system';
    onSelect = vi.fn<(mode: ThemeMode) => void>((mode) => {
      currentMode = mode;
    });
    focusItem = vi.fn<(index: number) => void>();
    focusTrigger = vi.fn<() => void>();
  });

  function makeMenu() {
    return createThemeMenu({
      getCurrentMode: () => currentMode,
      onSelect,
      focusItem,
      focusTrigger
    });
  }

  it('selects Light, Dark, and System themes, updates mode, closes menu, and restores trigger focus', () => {
    const menu = makeMenu();

    for (const target of ['light', 'dark', 'system'] as const) {
      menu.toggle();
      expect(menu.open).toBe(true);

      menu.select(target);
      expect(onSelect).toHaveBeenCalledWith(target);
      expect(currentMode).toBe(target);
      expect(menu.open).toBe(false);
      expect(focusTrigger).toHaveBeenCalled();
    }
  });

  it('dismisses on Escape from the menu and restores focus to the trigger', () => {
    const menu = makeMenu();
    menu.toggle();
    expect(menu.open).toBe(true);

    const esc = fakeKeyEvent('Escape');
    menu.handleMenuKeydown(esc);

    expect(esc.preventDefault).toHaveBeenCalledOnce();
    expect(menu.open).toBe(false);
    expect(focusTrigger).toHaveBeenCalledOnce();
  });

  it('moves focus across options with ArrowDown, ArrowUp, Home, and End with wrap-around', () => {
    currentMode = 'light';
    const menu = makeMenu();

    const triggerDown = fakeKeyEvent('ArrowDown');
    menu.handleTriggerKeydown(triggerDown);
    expect(triggerDown.preventDefault).toHaveBeenCalledOnce();
    expect(menu.open).toBe(true);
    expect(menu.activeIndex).toBe(0);
    expect(focusItem).toHaveBeenLastCalledWith(0);

    menu.handleMenuKeydown(fakeKeyEvent('ArrowDown'));
    expect(menu.activeIndex).toBe(1);
    expect(focusItem).toHaveBeenLastCalledWith(1);

    menu.handleMenuKeydown(fakeKeyEvent('ArrowDown'));
    expect(menu.activeIndex).toBe(2);
    expect(focusItem).toHaveBeenLastCalledWith(2);

    // Wraps from last back to first
    menu.handleMenuKeydown(fakeKeyEvent('ArrowDown'));
    expect(menu.activeIndex).toBe(0);
    expect(focusItem).toHaveBeenLastCalledWith(0);

    // Wraps from first back to last
    menu.handleMenuKeydown(fakeKeyEvent('ArrowUp'));
    expect(menu.activeIndex).toBe(2);
    expect(focusItem).toHaveBeenLastCalledWith(2);

    menu.handleMenuKeydown(fakeKeyEvent('Home'));
    expect(menu.activeIndex).toBe(0);
    expect(focusItem).toHaveBeenLastCalledWith(0);

    menu.handleMenuKeydown(fakeKeyEvent('End'));
    expect(menu.activeIndex).toBe(2);
    expect(focusItem).toHaveBeenLastCalledWith(2);
  });

  it('opens on last item with ArrowUp from trigger and dismisses on outside pointer down or Tab', () => {
    const menu = makeMenu();

    menu.handleTriggerKeydown(fakeKeyEvent('ArrowUp'));
    expect(menu.open).toBe(true);
    expect(menu.activeIndex).toBe(2);

    // Pointer down inside container keeps menu open
    menu.handleOutsidePointerDown(true);
    expect(menu.open).toBe(true);

    // Pointer down outside closes menu without stealing focus
    menu.handleOutsidePointerDown(false);
    expect(menu.open).toBe(false);
    expect(focusTrigger).not.toHaveBeenCalled();

    // Tab closes menu without calling preventDefault
    menu.toggle();
    const tab = fakeKeyEvent('Tab');
    menu.handleMenuKeydown(tab);
    expect(menu.open).toBe(false);
    expect(tab.preventDefault).not.toHaveBeenCalled();
  });
});
