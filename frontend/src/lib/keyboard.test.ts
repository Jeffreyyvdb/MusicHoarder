import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  canTogglePlaybackWithSpace,
  canTriggerCharacterShortcut,
  isSubmitEnter
} from './keyboard.ts';
import { shortcutPrefs } from './stores/shortcut-prefs.svelte.ts';

function keydown(init: {
  key: string;
  isComposing?: boolean;
  keyCode?: number;
  defaultPrevented?: boolean;
  repeat?: boolean;
  metaKey?: boolean;
  ctrlKey?: boolean;
  altKey?: boolean;
  shiftKey?: boolean;
  target?: unknown;
}): KeyboardEvent {
  return {
    key: init.key,
    isComposing: init.isComposing ?? false,
    keyCode: init.keyCode ?? (init.key === 'Enter' ? 13 : 0),
    defaultPrevented: init.defaultPrevented ?? false,
    repeat: init.repeat ?? false,
    metaKey: init.metaKey ?? false,
    ctrlKey: init.ctrlKey ?? false,
    altKey: init.altKey ?? false,
    shiftKey: init.shiftKey ?? false,
    target: init.target ?? null
  } as KeyboardEvent;
}

function fakeElement(opts: {
  tagName?: string;
  isContentEditable?: boolean;
  matchesClosest?: Record<string, Element | null>;
  containsEl?: Element | null;
}) {
  return {
    tagName: opts.tagName ?? 'DIV',
    isContentEditable: opts.isContentEditable ?? false,
    closest: (selector: string) => {
      for (const [needle, result] of Object.entries(opts.matchesClosest ?? {})) {
        if (selector.includes(needle)) return result;
      }
      return null;
    },
    contains: (el: Element | null) => opts.containsEl != null && el === opts.containsEl
  } as unknown as Element;
}

describe('isSubmitEnter', () => {
  it('accepts a plain Enter', () => {
    expect(isSubmitEnter(keydown({ key: 'Enter' }))).toBe(true);
  });

  it('ignores the Enter that confirms an IME composition (Chromium, Firefox)', () => {
    expect(isSubmitEnter(keydown({ key: 'Enter', isComposing: true, keyCode: 229 }))).toBe(false);
  });

  it("ignores Safari's confirming Enter, which arrives with isComposing already false", () => {
    expect(isSubmitEnter(keydown({ key: 'Enter', isComposing: false, keyCode: 229 }))).toBe(false);
  });

  it('ignores other keys', () => {
    expect(isSubmitEnter(keydown({ key: 'a' }))).toBe(false);
  });
});

describe('canTriggerCharacterShortcut', () => {
  afterEach(() => {
    shortcutPrefs.setEnabled(true);
    vi.unstubAllGlobals();
  });

  it('allows plain and Shift+character keystrokes when enabled', () => {
    expect(canTriggerCharacterShortcut(keydown({ key: 'k' }))).toBe(true);
    expect(canTriggerCharacterShortcut(keydown({ key: 'A', shiftKey: true }))).toBe(true);
  });

  it('rejects keystrokes when shortcutPrefs.enabled is false', () => {
    shortcutPrefs.setEnabled(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'k' }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 's' }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'A', shiftKey: true }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'h' }))).toBe(false);
  });

  it('respects an explicit enabled override', () => {
    expect(canTriggerCharacterShortcut(keydown({ key: 'k' }), { enabled: false })).toBe(false);
    shortcutPrefs.setEnabled(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'k' }), { enabled: true })).toBe(true);
  });

  it('rejects already-handled events and IME compositions', () => {
    expect(canTriggerCharacterShortcut(keydown({ key: 'k', defaultPrevented: true }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'k', isComposing: true }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'k', keyCode: 229 }))).toBe(false);
  });

  it('rejects keystrokes with Meta, Ctrl, or Alt modifiers', () => {
    expect(canTriggerCharacterShortcut(keydown({ key: 'k', metaKey: true }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'k', ctrlKey: true }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'k', altKey: true }))).toBe(false);
  });

  it('rejects keystrokes targeting editable elements or widget roles', () => {
    for (const tagName of ['INPUT', 'TEXTAREA', 'SELECT']) {
      expect(
        canTriggerCharacterShortcut(keydown({ key: 'k', target: fakeElement({ tagName }) }))
      ).toBe(false);
    }
    expect(
      canTriggerCharacterShortcut(
        keydown({ key: 'k', target: fakeElement({ isContentEditable: true }) })
      )
    ).toBe(false);
    expect(
      canTriggerCharacterShortcut(
        keydown({
          key: 'k',
          target: fakeElement({ matchesClosest: { '[contenteditable]': {} as Element } })
        })
      )
    ).toBe(false);
    for (const role of ['slider', 'menu', 'listbox', 'radiogroup', 'textbox', 'combobox']) {
      expect(
        canTriggerCharacterShortcut(
          keydown({
            key: 'k',
            target: fakeElement({ matchesClosest: { [`[role="${role}"]`]: {} as Element } })
          })
        )
      ).toBe(false);
    }
  });

  it('rejects when an open modal dialog or menu is present in document', () => {
    vi.stubGlobal('document', {
      querySelector: (selector: string) =>
        selector.includes('[role="dialog"]') ? ({} as Element) : null
    });
    expect(canTriggerCharacterShortcut(keydown({ key: 's' }))).toBe(false);

    vi.stubGlobal('document', {
      querySelector: (selector: string) =>
        selector.includes('[role="menu"]') ? ({} as Element) : null
    });
    expect(canTriggerCharacterShortcut(keydown({ key: 'k' }))).toBe(false);
  });

  it('allows shortcuts when owner lives inside the only open dialog, but blocks on other dialogs or menus', () => {
    const owner = fakeElement({ tagName: 'DIV' });
    const hostingDialog = fakeElement({ containsEl: owner });
    const overlayDialog = fakeElement({ containsEl: null });

    vi.stubGlobal('document', {
      querySelector: () => null,
      querySelectorAll: () => [hostingDialog]
    });
    expect(
      canTriggerCharacterShortcut(
        keydown({
          key: 'k',
          target: fakeElement({ matchesClosest: { '[role="dialog"]': hostingDialog } })
        }),
        { owner }
      )
    ).toBe(true);

    // Another dialog opened over the hosting dialog blocks the shortcut.
    vi.stubGlobal('document', {
      querySelector: () => null,
      querySelectorAll: () => [hostingDialog, overlayDialog]
    });
    expect(canTriggerCharacterShortcut(keydown({ key: 'k' }), { owner })).toBe(false);

    // An open menu always blocks even when owner is inside a dialog.
    vi.stubGlobal('document', {
      querySelector: (selector: string) =>
        selector.includes('[role="menu"]') ? ({} as Element) : null,
      querySelectorAll: () => [hostingDialog]
    });
    expect(canTriggerCharacterShortcut(keydown({ key: 'k' }), { owner })).toBe(false);
  });
});

describe('canTogglePlaybackWithSpace', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('allows an unmodified Space keydown on non-interactive targets', () => {
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ' }))).toBe(true);
    expect(
      canTogglePlaybackWithSpace(keydown({ key: ' ', target: fakeElement({ tagName: 'DIV' }) }))
    ).toBe(true);
  });

  it('rejects non-Space keys, repeats, defaultPrevented (e.g. VideoWatchTab), and modifiers', () => {
    expect(canTogglePlaybackWithSpace(keydown({ key: 'Enter' }))).toBe(false);
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ', repeat: true }))).toBe(false);
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ', defaultPrevented: true }))).toBe(false);
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ', metaKey: true }))).toBe(false);
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ', ctrlKey: true }))).toBe(false);
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ', altKey: true }))).toBe(false);
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ', shiftKey: true }))).toBe(false);
  });

  it('rejects interactive Space owners, fullscreen elements, and open menus', () => {
    for (const owner of [
      'button',
      'input',
      '[role="slider"]',
      '[role="menuitem"]',
      '[role="menu"]'
    ]) {
      expect(
        canTogglePlaybackWithSpace(
          keydown({
            key: ' ',
            target: fakeElement({ matchesClosest: { [owner]: {} as Element } })
          })
        )
      ).toBe(false);
    }

    vi.stubGlobal('document', { fullscreenElement: {} as Element });
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ' }))).toBe(false);

    vi.stubGlobal('document', {
      fullscreenElement: null,
      querySelector: (selector: string) =>
        selector.includes('[role="menu"]') ? ({} as Element) : null
    });
    expect(canTogglePlaybackWithSpace(keydown({ key: ' ' }))).toBe(false);
  });
});
