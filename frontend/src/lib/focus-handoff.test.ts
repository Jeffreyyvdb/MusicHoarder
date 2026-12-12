import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  captureFocusHandoff,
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

function installFakeDocument(activeElement: unknown, body = fakeElement()) {
  const doc = {
    activeElement,
    body,
    documentElement: fakeElement()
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
