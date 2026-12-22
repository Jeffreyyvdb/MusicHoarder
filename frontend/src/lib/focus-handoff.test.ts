import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  MAIN_CONTENT_SELECTOR,
  activeMenuContainer,
  captureBannerDismissHandoff,
  captureFocusHandoff,
  captureListRemovalHandoff,
  hasFocusWithin,
  isFocusableTarget,
  resolveFocusTarget
} from '#lib/focus-handoff.ts';

type FakeElementOptions = {
  isConnected?: boolean;
  hidden?: boolean;
  disabled?: boolean;
  inert?: boolean;
  attrs?: Record<string, string>;
  closestHidden?: boolean;
  closestMatch?: (selector: string) => Element | null;
};

function fakeElement(options: FakeElementOptions = {}) {
  const attrs = new Map<string, string>(Object.entries(options.attrs ?? {}));
  if (options.hidden) attrs.set('hidden', '');
  if (options.disabled) attrs.set('disabled', '');

  const el = {
    isConnected: options.isConnected ?? true,
    hidden: options.hidden ?? false,
    disabled: options.disabled ?? false,
    inert: options.inert ?? false,
    focus: vi.fn(),
    getAttribute: (name: string) => attrs.get(name) ?? null,
    hasAttribute: (name: string) => attrs.has(name),
    closest: (selector: string) => {
      if (options.closestMatch) return options.closestMatch(selector);
      return options.closestHidden && selector ? ({} as Element) : null;
    }
  };
  return el as unknown as HTMLElement & { focus: ReturnType<typeof vi.fn> };
}

function fakeContainer(contained: Set<unknown>) {
  return {
    contains: (node: Node | null) => contained.has(node)
  };
}

function installFakeDocument(
  activeElement: unknown,
  body = fakeElement(),
  queryMap: Record<string, HTMLElement | null> = {}
) {
  const doc = {
    activeElement,
    body,
    documentElement: fakeElement(),
    querySelector: vi.fn((selector: string) => queryMap[selector] ?? null)
  };
  vi.stubGlobal('document', doc);
  return doc;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('hasFocusWithin', () => {
  it('returns false when document is unavailable (SSR)', () => {
    vi.stubGlobal('document', undefined);
    const container = fakeContainer(new Set());
    expect(hasFocusWithin(container)).toBe(false);
  });

  it('checks single and multiple containers for document.activeElement', () => {
    const insideA = fakeElement();
    const insideB = fakeElement();
    const outside = fakeElement();
    const containerA = fakeContainer(new Set([insideA]));
    const containerB = fakeContainer(new Set([insideB]));

    const doc = installFakeDocument(insideA);
    expect(hasFocusWithin(containerA)).toBe(true);
    expect(hasFocusWithin(containerB)).toBe(false);
    expect(hasFocusWithin([containerA, containerB])).toBe(true);

    doc.activeElement = insideB;
    expect(hasFocusWithin([containerA, containerB])).toBe(true);

    doc.activeElement = outside;
    expect(hasFocusWithin([containerA, containerB])).toBe(false);
  });
});

describe('isFocusableTarget and resolveFocusTarget', () => {
  it('skips disconnected, hidden, aria-hidden, inert, and disabled targets', () => {
    const disconnected = fakeElement({ isConnected: false });
    const hidden = fakeElement({ hidden: true });
    const ariaHidden = fakeElement({ attrs: { 'aria-hidden': 'true' } });
    const hiddenAncestor = fakeElement({ closestHidden: true });
    const inert = fakeElement({ inert: true });
    const disabled = fakeElement({ disabled: true });
    const ariaDisabled = fakeElement({ attrs: { 'aria-disabled': 'true' } });
    const headingAnchor = fakeElement({ attrs: { tabindex: '-1' } });
    const fallback = fakeElement();

    expect(isFocusableTarget(null)).toBe(false);
    expect(isFocusableTarget(disconnected)).toBe(false);
    expect(isFocusableTarget(hidden)).toBe(false);
    expect(isFocusableTarget(ariaHidden)).toBe(false);
    expect(isFocusableTarget(hiddenAncestor)).toBe(false);
    expect(isFocusableTarget(inert)).toBe(false);
    expect(isFocusableTarget(disabled)).toBe(false);
    expect(isFocusableTarget(ariaDisabled)).toBe(false);
    expect(isFocusableTarget(headingAnchor)).toBe(true);

    const resolved = resolveFocusTarget([
      disconnected,
      hidden,
      ariaHidden,
      hiddenAncestor,
      inert,
      disabled,
      ariaDisabled,
      () => headingAnchor,
      fallback
    ]);
    expect(resolved).toBe(headingAnchor);
  });
});

describe('captureFocusHandoff', () => {
  it('focuses the first eligible candidate with preventScroll after tick() when focus was inside', async () => {
    const trigger = fakeElement();
    const replacement = fakeElement();
    const container = fakeContainer(new Set([trigger]));
    const doc = installFakeDocument(trigger);

    let mounted = false;
    const handoff = captureFocusHandoff(container);
    expect(handoff.hadFocus).toBe(true);

    // Simulate unmount dropping focus to document.body before tick resolves.
    doc.activeElement = doc.body;
    const pending = handoff.moveAfterTick([() => (mounted ? replacement : null)]);
    // Candidate should not be evaluated synchronously before tick().
    expect(replacement.focus).not.toHaveBeenCalled();

    mounted = true;
    const focused = await pending;
    expect(focused).toBe(replacement);
    expect(replacement.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('does not move focus when focus was outside the container at capture time', async () => {
    const outside = fakeElement();
    const replacement = fakeElement();
    const container = fakeContainer(new Set());
    installFakeDocument(outside);

    const handoff = captureFocusHandoff(container);
    expect(handoff.hadFocus).toBe(false);
    expect(handoff.shouldMove()).toBe(false);

    const focused = await handoff.moveAfterTick([replacement]);
    expect(focused).toBeNull();
    expect(replacement.focus).not.toHaveBeenCalled();
  });

  it('does not hijack focus when the user tabs away during an async operation', async () => {
    const saveButton = fakeElement();
    const outsideLink = fakeElement();
    const anchorInput = fakeElement();
    const container = fakeContainer(new Set([saveButton]));
    const doc = installFakeDocument(saveButton);

    const handoff = captureFocusHandoff(container);
    expect(handoff.hadFocus).toBe(true);
    expect(handoff.shouldMove()).toBe(true);

    // User tabs away to another connected control while save is in flight.
    doc.activeElement = outsideLink;
    expect(handoff.shouldMove()).toBe(false);

    const focused = await handoff.moveAfterTick([anchorInput]);
    expect(focused).toBeNull();
    expect(anchorInput.focus).not.toHaveBeenCalled();
  });

  it('still hands off focus if the previously focused element became disconnected on unmount', async () => {
    const trigger = fakeElement();
    const replacement = fakeElement();
    const container = fakeContainer(new Set([trigger]));
    installFakeDocument(trigger);

    const handoff = captureFocusHandoff(container);
    // Simulate an environment where activeElement still references the detached node.
    (trigger as unknown as { isConnected: boolean }).isConnected = false;

    const focused = await handoff.moveAfterTick([replacement]);
    expect(focused).toBe(replacement);
    expect(replacement.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });
});

describe('activeMenuContainer', () => {
  it('returns null during SSR or when activeElement is outside any menu container', () => {
    vi.stubGlobal('document', undefined);
    expect(activeMenuContainer()).toBeNull();

    const button = fakeElement();
    installFakeDocument(button);
    expect(activeMenuContainer()).toBeNull();
  });

  it('returns the closest portaled dropdown menu or bottom sheet holding activeElement', () => {
    const menuEl = fakeElement();
    const menuItem = fakeElement({
      closestMatch: (selector) => (selector.includes('dropdown-menu-content') ? menuEl : null)
    });
    installFakeDocument(menuItem);

    expect(activeMenuContainer()).toBe(menuEl);
  });
});

describe('captureListRemovalHandoff', () => {
  it('moves focus to the next sibling row when removing a middle item', async () => {
    const rowA = fakeElement();
    const rowB = fakeElement();
    const rowC = fakeElement();
    const heading = fakeElement({ attrs: { tabindex: '-1' } });
    const listContainer = fakeContainer(new Set([rowA, rowB, rowC]));
    const doc = installFakeDocument(rowB);

    const rows = new Map<string, HTMLElement>([
      ['a', rowA],
      ['b', rowB],
      ['c', rowC]
    ]);
    const handoff = captureListRemovalHandoff({
      containers: listContainer,
      keys: ['a', 'b', 'c'],
      removedIndex: 1,
      resolveItem: (key) => rows.get(key),
      fallbacks: [heading]
    });

    expect(handoff.hadFocus).toBe(true);
    expect(handoff.nextKey).toBe('c');
    expect(handoff.previousKey).toBe('a');

    // Simulate unmounting rowB dropping focus to document.body.
    rows.delete('b');
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(rowC);
    expect(rowC.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(rowA.focus).not.toHaveBeenCalled();
    expect(heading.focus).not.toHaveBeenCalled();
  });

  it('moves focus to the previous sibling row when removing the last item', async () => {
    const rowA = fakeElement();
    const rowB = fakeElement();
    const heading = fakeElement({ attrs: { tabindex: '-1' } });
    const listContainer = fakeContainer(new Set([rowA, rowB]));
    const doc = installFakeDocument(rowB);

    const rows = new Map<string, HTMLElement>([
      ['a', rowA],
      ['b', rowB]
    ]);
    const handoff = captureListRemovalHandoff({
      containers: listContainer,
      keys: ['a', 'b'],
      removedIndex: 1,
      resolveItem: (key) => rows.get(key),
      fallbacks: [heading]
    });

    expect(handoff.nextKey).toBeUndefined();
    expect(handoff.previousKey).toBe('a');

    rows.delete('b');
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(rowA);
    expect(rowA.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(heading.focus).not.toHaveBeenCalled();
  });

  it('falls back to the section anchor when removing the only item in a list', async () => {
    const rowA = fakeElement();
    const emptyState = fakeElement({ attrs: { tabindex: '-1' } });
    const listContainer = fakeContainer(new Set([rowA]));
    const doc = installFakeDocument(rowA);

    let emptyMounted = false;
    const rows = new Map<string, HTMLElement>([['a', rowA]]);
    const handoff = captureListRemovalHandoff({
      containers: listContainer,
      keys: ['a'],
      removedIndex: 0,
      resolveItem: (key) => rows.get(key),
      fallbacks: [() => (emptyMounted ? emptyState : null)]
    });

    expect(handoff.nextKey).toBeUndefined();
    expect(handoff.previousKey).toBeUndefined();

    rows.delete('a');
    emptyMounted = true;
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(emptyState);
    expect(emptyState.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('skips an ineligible next sibling and falls back to the previous sibling', async () => {
    const rowA = fakeElement();
    const rowB = fakeElement();
    const rowC = fakeElement({ disabled: true });
    const listContainer = fakeContainer(new Set([rowA, rowB, rowC]));
    const doc = installFakeDocument(rowB);

    const rows = new Map<string, HTMLElement>([
      ['a', rowA],
      ['b', rowB],
      ['c', rowC]
    ]);
    const handoff = captureListRemovalHandoff({
      containers: listContainer,
      keys: ['a', 'b', 'c'],
      removedIndex: 1,
      resolveItem: (key) => rows.get(key)
    });

    rows.delete('b');
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(rowA);
    expect(rowA.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(rowC.focus).not.toHaveBeenCalled();
  });

  it('supports async refresh handoff when focus stays lost, and aborts when the user tabs away', async () => {
    const menuItem = fakeElement();
    const nextTrigger = fakeElement();
    const outsideInput = fakeElement();
    const listContainer = fakeContainer(new Set());
    const menuContainer = fakeContainer(new Set([menuItem]));
    const doc = installFakeDocument(menuItem);

    // Case 1: menu closes, API + refresh finishes, focus still on body -> moves to next sibling.
    const rows = new Map<string, HTMLElement>([['invite-2', nextTrigger]]);
    const handoffA = captureListRemovalHandoff({
      containers: [listContainer, menuContainer],
      keys: ['invite-1', 'invite-2'],
      removedIndex: 0,
      resolveItem: (key) => rows.get(key)
    });
    doc.activeElement = doc.body;
    await Promise.resolve();
    const focusedA = await handoffA.complete();
    expect(focusedA).toBe(nextTrigger);
    expect(nextTrigger.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });

    // Case 2: user tabs away to another connected control while async revoke is in flight.
    nextTrigger.focus.mockClear();
    doc.activeElement = menuItem;
    const handoffB = captureListRemovalHandoff({
      containers: [listContainer, menuContainer],
      keys: ['invite-1', 'invite-2'],
      removedIndex: 0,
      resolveItem: (key) => rows.get(key)
    });
    doc.activeElement = outsideInput;
    await Promise.resolve();
    const focusedB = await handoffB.complete();
    expect(focusedB).toBeNull();
    expect(nextTrigger.focus).not.toHaveBeenCalled();
  });

  it('does not hijack focus when triggered by a pointer click while focus is outside the list', async () => {
    const outsideButton = fakeElement();
    const rowB = fakeElement();
    const listContainer = fakeContainer(new Set([rowB]));
    installFakeDocument(outsideButton);

    const handoff = captureListRemovalHandoff({
      containers: listContainer,
      keys: ['a', 'b'],
      removedIndex: 0,
      resolveItem: () => rowB
    });

    expect(handoff.hadFocus).toBe(false);
    const focused = await handoff.complete();
    expect(focused).toBeNull();
    expect(rowB.focus).not.toHaveBeenCalled();
  });
});

describe('captureBannerDismissHandoff', () => {
  it('moves focus to the first eligible fallback candidate with preventScroll', async () => {
    const dismissButton = fakeElement();
    const headingAnchor = fakeElement({ attrs: { tabindex: '-1' } });
    const mainContent = fakeElement({ attrs: { tabindex: '-1' } });
    const bannerContainer = fakeContainer(new Set([dismissButton]));
    const doc = installFakeDocument(dismissButton, fakeElement(), {
      [MAIN_CONTENT_SELECTOR]: mainContent
    });

    const handoff = captureBannerDismissHandoff({
      containers: bannerContainer,
      fallbacks: [() => headingAnchor]
    });
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(headingAnchor);
    expect(headingAnchor.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(mainContent.focus).not.toHaveBeenCalled();
  });

  it('falls back to #mh-content by default when no explicit fallback is available', async () => {
    const dismissButton = fakeElement();
    const mainContent = fakeElement({ attrs: { tabindex: '-1' } });
    const bannerContainer = fakeContainer(new Set([dismissButton]));
    const doc = installFakeDocument(dismissButton, fakeElement(), {
      [MAIN_CONTENT_SELECTOR]: mainContent
    });

    const handoff = captureBannerDismissHandoff({
      containers: bannerContainer,
      fallbacks: [() => null]
    });
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(mainContent);
    expect(mainContent.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('keeps focus inside a sheet or dialog when fallbackToMain is false', async () => {
    const dismissButton = fakeElement();
    const mainContent = fakeElement({ attrs: { tabindex: '-1' } });
    const bannerContainer = fakeContainer(new Set([dismissButton]));
    const doc = installFakeDocument(dismissButton, fakeElement(), {
      [MAIN_CONTENT_SELECTOR]: mainContent
    });

    const handoff = captureBannerDismissHandoff({
      containers: bannerContainer,
      fallbackToMain: false,
      fallbacks: [() => null]
    });
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBeNull();
    expect(mainContent.focus).not.toHaveBeenCalled();
  });

  it('does not move focus when the banner is dismissed while focus is outside it', async () => {
    const outsideLink = fakeElement();
    const mainContent = fakeElement({ attrs: { tabindex: '-1' } });
    const bannerContainer = fakeContainer(new Set());
    installFakeDocument(outsideLink, fakeElement(), {
      [MAIN_CONTENT_SELECTOR]: mainContent
    });

    const handoff = captureBannerDismissHandoff({ containers: bannerContainer });
    const focused = await handoff.complete();
    expect(focused).toBeNull();
    expect(mainContent.focus).not.toHaveBeenCalled();
  });
});
