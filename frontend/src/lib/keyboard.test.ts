import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  ALLOW_GLOBAL_SHORTCUTS_ATTR,
  canTogglePlaybackWithSpace,
  canTriggerCharacterShortcut,
  isApplePlatform,
  isSubmitEnter,
  resolveGlobalPlaybackShortcut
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
  attributes?: string[];
}) {
  const attrs = new Set(opts.attributes);
  return {
    tagName: opts.tagName ?? 'DIV',
    isContentEditable: opts.isContentEditable ?? false,
    closest: (selector: string) => {
      for (const [needle, result] of Object.entries(opts.matchesClosest ?? {})) {
        if (selector.includes(needle)) return result;
      }
      return null;
    },
    contains: (el: Element | null) => opts.containsEl != null && el === opts.containsEl,
    hasAttribute: (name: string) => attrs.has(name)
  } as unknown as Element;
}

describe('isSubmitEnter', () => {
  it('accepts a plain Enter', () => {
    expect(isSubmitEnter(keydown({ key: 'Enter' }))).toBe(true);
  });

  it("ignores Safari's confirming Enter, which arrives with isComposing already false", () => {
    expect(isSubmitEnter(keydown({ key: 'Enter', isComposing: false, keyCode: 229 }))).toBe(false);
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

  it('ignores exempt dialogs only when allowExemptDialogs is true and still blocks nested non-exempt dialogs', () => {
    const exemptDialog = fakeElement({ attributes: [ALLOW_GLOBAL_SHORTCUTS_ATTR] });
    const nestedDialog = fakeElement({});
    const targetInExempt = fakeElement({ matchesClosest: { '[role="dialog"]': exemptDialog } });
    const targetInNested = fakeElement({ matchesClosest: { '[role="dialog"]': nestedDialog } });

    vi.stubGlobal('document', {
      querySelector: (selector: string) =>
        selector.includes('[role="dialog"]') ? exemptDialog : null,
      querySelectorAll: () => [exemptDialog]
    });

    // View-scoped callers (default allowExemptDialogs: false) stay blocked by Now Playing.
    expect(canTriggerCharacterShortcut(keydown({ key: 's', target: targetInExempt }))).toBe(false);
    expect(canTriggerCharacterShortcut(keydown({ key: 'h' }))).toBe(false);

    // Callers that opt in allow shortcuts when only the exempt dialog is open.
    expect(
      canTriggerCharacterShortcut(keydown({ key: 'n', target: targetInExempt }), {
        allowExemptDialogs: true
      })
    ).toBe(true);
    expect(canTriggerCharacterShortcut(keydown({ key: 'n' }), { allowExemptDialogs: true })).toBe(
      true
    );

    // A non-exempt dialog opened over the exempt dialog blocks shortcuts again.
    vi.stubGlobal('document', {
      querySelector: () => null,
      querySelectorAll: () => [exemptDialog, nestedDialog]
    });
    expect(
      canTriggerCharacterShortcut(keydown({ key: 'n', target: targetInExempt }), {
        allowExemptDialogs: true
      })
    ).toBe(false);
    expect(
      canTriggerCharacterShortcut(keydown({ key: 'n', target: targetInNested }), {
        allowExemptDialogs: true
      })
    ).toBe(false);

    // An open menu over an exempt dialog still blocks.
    vi.stubGlobal('document', {
      querySelector: (selector: string) =>
        selector.includes('[role="menu"]') ? ({} as Element) : null,
      querySelectorAll: () => [exemptDialog]
    });
    expect(
      canTriggerCharacterShortcut(keydown({ key: 'n', target: targetInExempt }), {
        allowExemptDialogs: true
      })
    ).toBe(false);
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

describe('isApplePlatform', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('prefers navigator.userAgentData.platform when present and non-empty', () => {
    for (const platform of ['macOS', 'iOS', 'iPhone', 'iPad', 'iPod']) {
      vi.stubGlobal('navigator', {
        userAgentData: { platform },
        userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)'
      });
      expect(isApplePlatform()).toBe(true);
    }

    for (const platform of ['Windows', 'Linux', 'Android', 'ChromeOS']) {
      vi.stubGlobal('navigator', {
        userAgentData: { platform },
        userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)'
      });
      expect(isApplePlatform()).toBe(false);
    }
  });

  it('falls back to navigator.userAgent when userAgentData.platform is empty', () => {
    vi.stubGlobal('navigator', {
      userAgentData: { platform: '' },
      userAgent:
        'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko)'
    });
    expect(isApplePlatform()).toBe(true);

    vi.stubGlobal('navigator', {
      userAgentData: { platform: '' },
      userAgent: 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36'
    });
    expect(isApplePlatform()).toBe(false);
  });

  it('falls back to navigator.userAgent when userAgentData is absent', () => {
    const appleUserAgents = [
      'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15',
      'Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1',
      'Mozilla/5.0 (iPad; CPU OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1',
      'Mozilla/5.0 (iPod touch; CPU iPhone OS 15_0 like Mac OS X) AppleWebKit/605.1.15'
    ];
    for (const userAgent of appleUserAgents) {
      vi.stubGlobal('navigator', { userAgent });
      expect(isApplePlatform()).toBe(true);
    }

    const nonAppleUserAgents = [
      'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36',
      'Mozilla/5.0 (X11; Linux x86_64; rv:128.0) Gecko/20100101 Firefox/128.0',
      'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Mobile Safari/537.36'
    ];
    for (const userAgent of nonAppleUserAgents) {
      vi.stubGlobal('navigator', { userAgent });
      expect(isApplePlatform()).toBe(false);
    }
  });
});

describe('resolveGlobalPlaybackShortcut', () => {
  afterEach(() => {
    shortcutPrefs.setEnabled(true);
    vi.unstubAllGlobals();
  });

  it('maps every supported playback and shell shortcut', () => {
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n' }))).toBe('nextTrack');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'p' }))).toBe('previousTrack');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'j' }))).toBe('seekBackward');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'l' }))).toBe('seekForward');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'm' }))).toBe('toggleMute');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'S', shiftKey: true }))).toBe(
      'toggleShuffle'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'r' }))).toBe('cycleRepeat');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/' }))).toBe('openSearch');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '?', shiftKey: true }))).toBe(
      'toggleShortcutHelp'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '?' }))).toBe('toggleShortcutHelp');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true }))).toBe(
      'volumeUp'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowDown', shiftKey: true }))).toBe(
      'volumeDown'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true }))).toBe(
      'toggleShortcutHelp'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', ctrlKey: true }))).toBe(
      'toggleShortcutHelp'
    );
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: '?', metaKey: true, shiftKey: true }))
    ).toBe('toggleShortcutHelp');
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: '?', ctrlKey: true, shiftKey: true }))
    ).toBe('toggleShortcutHelp');
  });

  it('does not conflict with inbox view-scoped shortcuts or plain arrow keys', () => {
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 's' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'R', shiftKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'A', shiftKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowDown' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'N', shiftKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'P', shiftKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'M', shiftKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'J', shiftKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'L', shiftKey: true }))).toBeNull();
  });

  it('disables single-key shortcuts when shortcutPrefs.enabled is false while keeping Shift+Arrows and Cmd/Ctrl+/', () => {
    shortcutPrefs.setEnabled(false);

    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'p' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'j' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'l' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'm' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'S', shiftKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'r' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '?', shiftKey: true }))).toBeNull();

    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true }))).toBe(
      'volumeUp'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowDown', shiftKey: true }))).toBe(
      'volumeDown'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true }))).toBe(
      'toggleShortcutHelp'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', ctrlKey: true }))).toBe(
      'toggleShortcutHelp'
    );
  });

  it('defers when defaultPrevented or during IME composition', () => {
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'm', defaultPrevented: true }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(
        keydown({ key: 'ArrowUp', shiftKey: true, defaultPrevented: true })
      )
    ).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true, defaultPrevented: true }))
    ).toBeNull();

    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', isComposing: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', keyCode: 229 }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true, isComposing: true }))
    ).toBeNull();
  });

  it('blocks character and Shift+Arrow shortcuts on editable targets, widget roles, and open dialogs/menus', () => {
    for (const tagName of ['INPUT', 'TEXTAREA', 'SELECT']) {
      const target = fakeElement({ tagName });
      expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', target }))).toBeNull();
      expect(
        resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true, target }))
      ).toBeNull();
    }

    const editable = fakeElement({ isContentEditable: true });
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'j', target: editable }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowDown', shiftKey: true, target: editable }))
    ).toBeNull();

    const slider = fakeElement({ matchesClosest: { '[role="slider"]': {} as Element } });
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'l', target: slider }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true, target: slider }))
    ).toBeNull();

    vi.stubGlobal('document', {
      querySelector: (selector: string) =>
        selector.includes('[role="dialog"]') ? ({} as Element) : null
    });
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '?' }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true }))).toBeNull();
    // Cmd/Ctrl+/ still toggles shortcut help when a dialog is open.
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true }))).toBe(
      'toggleShortcutHelp'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', ctrlKey: true }))).toBe(
      'toggleShortcutHelp'
    );
  });

  it('suppresses key repeat on discrete toggles while allowing repeat on seek and volume steps', () => {
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', repeat: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'p', repeat: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'm', repeat: true }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'S', shiftKey: true, repeat: true }))
    ).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'r', repeat: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', repeat: true }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: '?', shiftKey: true, repeat: true }))
    ).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true, repeat: true }))
    ).toBeNull();

    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'j', repeat: true }))).toBe('seekBackward');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'l', repeat: true }))).toBe('seekForward');
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true, repeat: true }))
    ).toBe('volumeUp');
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowDown', shiftKey: true, repeat: true }))
    ).toBe('volumeDown');
  });

  it('rejects Alt chords and unrelated Meta/Ctrl chords', () => {
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', altKey: true }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true, altKey: true }))
    ).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true, altKey: true }))
    ).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', metaKey: true }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'r', ctrlKey: true }))).toBeNull();
  });

  it('resolves all global shortcuts inside an exempt dialog and blocks when a secondary dialog opens over it', () => {
    const nowPlayingDialog = fakeElement({ attributes: [ALLOW_GLOBAL_SHORTCUTS_ATTR] });
    const secondaryDialog = fakeElement({});
    const target = fakeElement({ matchesClosest: { '[role="dialog"]': nowPlayingDialog } });

    vi.stubGlobal('document', {
      querySelector: () => null,
      querySelectorAll: () => [nowPlayingDialog]
    });

    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', target }))).toBe('nextTrack');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'p', target }))).toBe('previousTrack');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'j', target }))).toBe('seekBackward');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'l', target }))).toBe('seekForward');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'm', target }))).toBe('toggleMute');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'S', shiftKey: true, target }))).toBe(
      'toggleShuffle'
    );
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'r', target }))).toBe('cycleRepeat');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true, target }))).toBe(
      'volumeUp'
    );
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowDown', shiftKey: true, target }))
    ).toBe('volumeDown');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', target }))).toBe('openSearch');
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '?', shiftKey: true, target }))).toBe(
      'toggleShortcutHelp'
    );

    // Still respects defaultPrevented (e.g. VideoWatchTab capture-phase M handler) inside Now Playing.
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'm', target, defaultPrevented: true }))
    ).toBeNull();

    // Still respects shortcutPrefs.enabled inside Now Playing (WCAG 2.2 SC 2.1.4).
    shortcutPrefs.setEnabled(false);
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', target }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true, target }))).toBe(
      'volumeUp'
    );
    shortcutPrefs.setEnabled(true);

    // Secondary modal opened over Now Playing blocks single-character and Shift+Arrow shortcuts.
    vi.stubGlobal('document', {
      querySelector: () => null,
      querySelectorAll: () => [nowPlayingDialog, secondaryDialog]
    });
    expect(resolveGlobalPlaybackShortcut(keydown({ key: 'n', target }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', target }))).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '?', target }))).toBeNull();
    expect(
      resolveGlobalPlaybackShortcut(keydown({ key: 'ArrowUp', shiftKey: true, target }))
    ).toBeNull();
    expect(resolveGlobalPlaybackShortcut(keydown({ key: '/', metaKey: true, target }))).toBe(
      'toggleShortcutHelp'
    );
  });
});
