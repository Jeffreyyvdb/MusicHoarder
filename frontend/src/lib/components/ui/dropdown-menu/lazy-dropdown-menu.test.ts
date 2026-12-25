import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  createLazyMenuFocusCoordinator,
  focusElement,
  focusMenuItem,
  handleMenuTriggerKeyDown,
  isElementFocused,
  resetDropdownMenuModuleCache
} from './lazy-dropdown-menu.ts';
import LazyDropdownMenu from './LazyDropdownMenu.svelte';

vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

function makeFakeElement(opts: { isConnected?: boolean; ariaControls?: string | null } = {}) {
  return {
    isConnected: opts.isConnected ?? true,
    focus: vi.fn(),
    getAttribute: (attr: string) => (attr === 'aria-controls' ? (opts.ariaControls ?? null) : null)
  } as unknown as HTMLElement & { focus: ReturnType<typeof vi.fn> };
}

function makeKeyEvent(key: string, defaultPrevented = false) {
  const preventDefault = vi.fn();
  return {
    event: { key, defaultPrevented, preventDefault } as unknown as KeyboardEvent,
    preventDefault
  };
}

describe('LazyDropdownMenu', () => {
  beforeEach(() => {
    resetDropdownMenuModuleCache();
  });

  it('opens on ArrowDown, ArrowUp, and click, cancels on Escape while open, and ignores prevented events', () => {
    const onOpenChange = vi.fn();
    let triggerProps: Record<string, unknown> = {};
    const trigger = createRawSnippet((getArgs: () => { props: Record<string, unknown> }) => {
      triggerProps = getArgs().props;
      return { render: () => '<button type="button">Menu</button>' };
    });
    const content = createRawSnippet(() => ({ render: () => '<div>Items</div>' }));

    const { body } = render(LazyDropdownMenu, {
      props: { trigger, content, onOpenChange }
    });
    expect(body).toContain('Menu');

    const preventedClick = { defaultPrevented: true, detail: 0 } as MouseEvent;
    (triggerProps.onclick as (e: MouseEvent) => void)(preventedClick);
    expect(onOpenChange).not.toHaveBeenCalled();

    const arrowDown = makeKeyEvent('ArrowDown');
    (triggerProps.onkeydown as (e: KeyboardEvent) => void)(arrowDown.event);
    expect(arrowDown.preventDefault).toHaveBeenCalledTimes(1);
    expect(onOpenChange).toHaveBeenCalledWith(true);

    onOpenChange.mockClear();
    const arrowUp = makeKeyEvent('ArrowUp');
    (triggerProps.onkeydown as (e: KeyboardEvent) => void)(arrowUp.event);
    expect(arrowUp.preventDefault).toHaveBeenCalledTimes(1);
    expect(onOpenChange).toHaveBeenCalledWith(true);

    onOpenChange.mockClear();
    const normalClick = { defaultPrevented: false, detail: 1 } as MouseEvent;
    (triggerProps.onclick as (e: MouseEvent) => void)(normalClick);
    expect(onOpenChange).toHaveBeenCalledWith(true);
  });

  it('cancels a pending open on Escape when open is true without cancelling when closed', () => {
    const onOpenChange = vi.fn();
    let triggerProps: Record<string, unknown> = {};
    const trigger = createRawSnippet((getArgs: () => { props: Record<string, unknown> }) => {
      triggerProps = getArgs().props;
      return { render: () => '<button type="button">Menu</button>' };
    });
    const content = createRawSnippet(() => ({ render: () => '<div>Items</div>' }));

    const openRender = render(LazyDropdownMenu, {
      props: { open: true, trigger, content, onOpenChange }
    });
    expect(openRender.body).toContain('Menu');

    const escape = makeKeyEvent('Escape');
    (triggerProps.onkeydown as (e: KeyboardEvent) => void)(escape.event);
    expect(escape.preventDefault).toHaveBeenCalledTimes(1);
    expect(onOpenChange).toHaveBeenCalledWith(false);

    onOpenChange.mockClear();
    const closedRender = render(LazyDropdownMenu, {
      props: { open: false, trigger, content, onOpenChange }
    });
    expect(closedRender.body).toContain('Menu');
    const escapeClosed = makeKeyEvent('Escape');
    (triggerProps.onkeydown as (e: KeyboardEvent) => void)(escapeClosed.event);
    expect(escapeClosed.preventDefault).not.toHaveBeenCalled();
    expect(onOpenChange).not.toHaveBeenCalled();
  });

  it('maps ArrowDown to first, ArrowUp to last, and Escape while open to cancel in handleMenuTriggerKeyDown', () => {
    const onOpen = vi.fn();
    const onCancel = vi.fn();

    const down = makeKeyEvent('ArrowDown');
    expect(handleMenuTriggerKeyDown(down.event, { open: false, onOpen, onCancel })).toBe(true);
    expect(down.preventDefault).toHaveBeenCalledTimes(1);
    expect(onOpen).toHaveBeenCalledWith('first');

    const up = makeKeyEvent('ArrowUp');
    expect(handleMenuTriggerKeyDown(up.event, { open: false, onOpen, onCancel })).toBe(true);
    expect(up.preventDefault).toHaveBeenCalledTimes(1);
    expect(onOpen).toHaveBeenCalledWith('last');

    const escOpen = makeKeyEvent('Escape');
    expect(handleMenuTriggerKeyDown(escOpen.event, { open: true, onOpen, onCancel })).toBe(true);
    expect(escOpen.preventDefault).toHaveBeenCalledTimes(1);
    expect(onCancel).toHaveBeenCalledTimes(1);

    const escClosed = makeKeyEvent('Escape');
    expect(handleMenuTriggerKeyDown(escClosed.event, { open: false, onOpen, onCancel })).toBe(
      false
    );
    expect(escClosed.preventDefault).not.toHaveBeenCalled();

    const prevented = makeKeyEvent('ArrowUp', true);
    expect(handleMenuTriggerKeyDown(prevented.event, { open: false, onOpen, onCancel })).toBe(
      false
    );
  });

  it('restores trigger focus with preventScroll across chunk load, error, and retry swaps', async () => {
    const coordinator = createLazyMenuFocusCoordinator();
    const oldTrigger = makeFakeElement();
    const newTrigger = makeFakeElement();
    const fakeDoc = { activeElement: oldTrigger as Element | null };

    expect(isElementFocused(oldTrigger, fakeDoc)).toBe(true);
    expect(isElementFocused(newTrigger, fakeDoc)).toBe(false);

    // Swap when Loaded resolves while open is false (e.g. user cancelled or closed before resolve).
    const restoredOnLoad = await coordinator.restoreTriggerFocus(
      isElementFocused(oldTrigger, fakeDoc),
      () => newTrigger,
      () => true,
      async () => {}
    );
    expect(restoredOnLoad).toBe(true);
    expect(newTrigger.focus).toHaveBeenCalledTimes(1);
    expect(newTrigger.focus).toHaveBeenLastCalledWith({ preventScroll: true });

    // Exhausted error resets open to false and keeps focus on the trigger (or inline error trigger).
    const errorTrigger = makeFakeElement();
    const restoredOnError = await coordinator.restoreTriggerFocus(
      true,
      () => errorTrigger,
      () => true,
      async () => {}
    );
    expect(restoredOnError).toBe(true);
    expect(errorTrigger.focus).toHaveBeenCalledWith({ preventScroll: true });

    // Does not steal focus when trigger did not hold focus or condition became false.
    const unfocusedTrigger = makeFakeElement();
    expect(
      await coordinator.restoreTriggerFocus(
        false,
        () => unfocusedTrigger,
        () => true,
        async () => {}
      )
    ).toBe(false);
    expect(
      await coordinator.restoreTriggerFocus(
        true,
        () => unfocusedTrigger,
        () => false,
        async () => {}
      )
    ).toBe(false);
    expect(unfocusedTrigger.focus).not.toHaveBeenCalled();

    // Disconnected elements are not focused.
    const disconnected = makeFakeElement({ isConnected: false });
    expect(focusElement(disconnected)).toBe(false);
    expect(disconnected.focus).not.toHaveBeenCalled();
  });

  it('focuses the last menu item after ArrowUp and the first item after ArrowDown, and aborts if cancelled', async () => {
    const coordinator = createLazyMenuFocusCoordinator();
    const firstItem = makeFakeElement();
    const lastItem = makeFakeElement();
    const menuEl = {
      querySelectorAll: () => [firstItem, lastItem]
    } as unknown as HTMLElement;
    const trigger = makeFakeElement({ ariaControls: 'menu-1' });
    const fakeDoc = {
      querySelector: (selector: string) => (selector === '[id="menu-1"]' ? menuEl : null)
    };

    // ArrowUp -> last item
    coordinator.setPendingFocusTarget('last');
    const focusedLast = await coordinator.flushMenuItemFocus(
      () => trigger,
      () => true,
      async () => {},
      fakeDoc
    );
    expect(focusedLast).toBe(true);
    expect(lastItem.focus).toHaveBeenCalledTimes(1);
    expect(lastItem.focus).toHaveBeenLastCalledWith({ preventScroll: true });
    expect(firstItem.focus).not.toHaveBeenCalled();

    // ArrowDown -> first item
    coordinator.setPendingFocusTarget('first');
    const focusedFirst = await coordinator.flushMenuItemFocus(
      () => trigger,
      () => true,
      async () => {},
      fakeDoc
    );
    expect(focusedFirst).toBe(true);
    expect(firstItem.focus).toHaveBeenCalledTimes(1);
    expect(firstItem.focus).toHaveBeenLastCalledWith({ preventScroll: true });

    // Cancelled via Escape before ticks finish -> no item focus
    lastItem.focus.mockClear();
    coordinator.setPendingFocusTarget('last');
    let tickCount = 0;
    const cancelled = await coordinator.flushMenuItemFocus(
      () => trigger,
      () => tickCount < 1,
      async () => {
        tickCount += 1;
      },
      fakeDoc
    );
    expect(cancelled).toBe(false);
    expect(lastItem.focus).not.toHaveBeenCalled();

    // Fallback selector when aria-controls is absent
    const fallbackDoc = {
      querySelector: () => menuEl
    };
    expect(focusMenuItem(makeFakeElement(), 'last', fallbackDoc)).toBe(true);
    expect(lastItem.focus).toHaveBeenCalledTimes(1);
  });
});
