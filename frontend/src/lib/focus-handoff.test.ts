import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  MAIN_CONTENT_SELECTOR,
  captureBannerDismissHandoff,
  captureFilterRemovalHandoff,
  captureFocusHandoff,
  captureListRemovalHandoff,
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
    closest: (selector: string) => (options.closestHidden && selector ? ({} as Element) : null)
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
    const focusedB = await handoffB.complete();
    expect(focusedB).toBeNull();
    expect(nextTrigger.focus).not.toHaveBeenCalled();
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
});

describe('captureFilterRemovalHandoff', () => {
  it('moves focus to the next remaining chip when removing a middle chip', async () => {
    const genreChip = fakeElement();
    const decadeChip = fakeElement();
    const formatChip = fakeElement();
    const clearBtn = fakeElement();
    const group = fakeContainer(new Set([genreChip, decadeChip, formatChip, clearBtn]));
    const doc = installFakeDocument(decadeChip);

    const chips = new Map<string, HTMLElement>([
      ['genre', genreChip],
      ['decade', decadeChip],
      ['format', formatChip]
    ]);
    const handoff = captureFilterRemovalHandoff({
      containers: group,
      keys: ['genre', 'decade', 'format'],
      removedKey: 'decade',
      resolveChip: (key) => chips.get(key),
      fallbacks: [() => clearBtn]
    });

    chips.delete('decade');
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(formatChip);
    expect(formatChip.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(genreChip.focus).not.toHaveBeenCalled();
    expect(clearBtn.focus).not.toHaveBeenCalled();
  });

  it('moves focus to the previous remaining chip when removing the last chip', async () => {
    const genreChip = fakeElement();
    const formatChip = fakeElement();
    const clearBtn = fakeElement();
    const group = fakeContainer(new Set([genreChip, formatChip, clearBtn]));
    const doc = installFakeDocument(formatChip);

    const chips = new Map<string, HTMLElement>([
      ['genre', genreChip],
      ['format', formatChip]
    ]);
    const handoff = captureFilterRemovalHandoff({
      containers: group,
      keys: ['genre', 'format'],
      removedKey: 'format',
      resolveChip: (key) => chips.get(key),
      fallbacks: [() => clearBtn]
    });

    chips.delete('format');
    doc.activeElement = doc.body;

    const focused = await handoff.complete();
    expect(focused).toBe(genreChip);
    expect(genreChip.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(clearBtn.focus).not.toHaveBeenCalled();
  });

  it('falls back from Clear to toolbar trigger to #mh-content when removing the only chip', async () => {
    const onlyChip = fakeElement();
    const clearBtn = fakeElement();
    const sortTrigger = fakeElement();
    const mainContent = fakeElement({ attrs: { tabindex: '-1' } });
    const group = fakeContainer(new Set([onlyChip, clearBtn]));
    const doc = installFakeDocument(onlyChip, fakeElement(), {
      [MAIN_CONTENT_SELECTOR]: mainContent
    });

    // Case 1: Clear remains connected (e.g. another non-chip browse param like ?year= is active).
    const handoffToClear = captureFilterRemovalHandoff({
      containers: group,
      keys: ['genre'],
      removedKey: 'genre',
      resolveChip: () => null,
      fallbacks: [() => clearBtn, () => sortTrigger]
    });
    doc.activeElement = doc.body;
    expect(await handoffToClear.complete()).toBe(clearBtn);
    expect(clearBtn.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });

    // Case 2: Clear unmounted, toolbar trigger stays connected.
    (clearBtn as unknown as { isConnected: boolean }).isConnected = false;
    doc.activeElement = onlyChip;
    const handoffToTrigger = captureFilterRemovalHandoff({
      containers: group,
      keys: ['genre'],
      removedKey: 'genre',
      resolveChip: () => null,
      fallbacks: [() => clearBtn, () => sortTrigger]
    });
    doc.activeElement = doc.body;
    expect(await handoffToTrigger.complete()).toBe(sortTrigger);
    expect(sortTrigger.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });

    // Case 3: Both Clear and toolbar trigger unmounted -> falls back to #mh-content.
    (sortTrigger as unknown as { isConnected: boolean }).isConnected = false;
    doc.activeElement = onlyChip;
    const handoffToMain = captureFilterRemovalHandoff({
      containers: group,
      keys: ['genre'],
      removedKey: 'genre',
      resolveChip: () => null,
      fallbacks: [() => clearBtn, () => sortTrigger]
    });
    doc.activeElement = doc.body;
    expect(await handoffToMain.complete()).toBe(mainContent);
    expect(mainContent.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('handles full-strip Clear handoff with ordered fallbacks and #mh-content default', async () => {
    const clearBtn = fakeElement();
    const activePill = fakeElement();
    const firstPill = fakeElement();
    const mainContent = fakeElement({ attrs: { tabindex: '-1' } });
    const container = fakeContainer(new Set([clearBtn]));
    const doc = installFakeDocument(clearBtn, fakeElement(), {
      [MAIN_CONTENT_SELECTOR]: mainContent
    });

    const handoff = captureFilterRemovalHandoff({
      containers: container,
      fallbacks: [() => activePill, () => firstPill]
    });
    doc.activeElement = doc.body;

    expect(await handoff.complete()).toBe(activePill);
    expect(activePill.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(firstPill.focus).not.toHaveBeenCalled();
    expect(mainContent.focus).not.toHaveBeenCalled();

    // When all explicit fallbacks are unavailable, falls back to #mh-content.
    doc.activeElement = clearBtn;
    const handoffMain = captureFilterRemovalHandoff({
      containers: container,
      fallbacks: [() => null]
    });
    doc.activeElement = doc.body;

    expect(await handoffMain.complete()).toBe(mainContent);
    expect(mainContent.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('waits for an async URL update before resolving candidates and aborts if focus moves away', async () => {
    const clearBtn = fakeElement();
    const firstChip = fakeElement();
    const outsideInput = fakeElement();
    const container = fakeContainer(new Set([clearBtn]));
    const doc = installFakeDocument(clearBtn);

    let resolveNav!: () => void;
    const pendingNav = new Promise<void>((resolve) => {
      resolveNav = resolve;
    });
    let unmounted = false;

    const handoff = captureFilterRemovalHandoff({
      containers: container,
      fallbacks: [() => (unmounted ? firstChip : null)]
    });
    const completion = handoff.complete(pendingNav);
    // Must not resolve candidates before the async navigation finishes.
    expect(firstChip.focus).not.toHaveBeenCalled();

    unmounted = true;
    doc.activeElement = doc.body;
    resolveNav();

    expect(await completion).toBe(firstChip);
    expect(firstChip.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });

    // If the user tabs away while navigation is in flight, no focus call is made.
    firstChip.focus.mockClear();
    doc.activeElement = clearBtn;
    let resolveNav2!: () => void;
    const pendingNav2 = new Promise<void>((resolve) => {
      resolveNav2 = resolve;
    });
    const handoff2 = captureFilterRemovalHandoff({
      containers: container,
      fallbacks: [() => firstChip]
    });
    const completion2 = handoff2.complete(pendingNav2);
    doc.activeElement = outsideInput;
    resolveNav2();

    expect(await completion2).toBeNull();
    expect(firstChip.focus).not.toHaveBeenCalled();
  });

  it('makes no focus call when focus was outside the filter strip at capture time', async () => {
    const outsideBtn = fakeElement();
    const chip = fakeElement();
    const fallback = fakeElement();
    const group = fakeContainer(new Set([chip]));
    installFakeDocument(outsideBtn);

    const handoff = captureFilterRemovalHandoff({
      containers: group,
      keys: ['genre'],
      removedKey: 'genre',
      resolveChip: () => null,
      fallbacks: [() => fallback]
    });

    expect(handoff.hadFocus).toBe(false);
    expect(await handoff.complete(Promise.resolve())).toBeNull();
    expect(fallback.focus).not.toHaveBeenCalled();
  });
});
