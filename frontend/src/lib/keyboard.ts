import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';

/**
 * Enter-to-submit that is safe for an input method editor (IME).
 *
 * Japanese, Chinese and Korean keyboards use Return to confirm the text being composed. A field
 * that submits on Enter must ignore that keystroke, or it submits half-typed text. `isComposing`
 * says so in Chromium and Firefox, but Safari has already reset it to false when the confirming
 * keydown arrives (WebKit bug 165004). Every browser reports `keyCode` 229 for a keystroke the IME
 * handled, Safari included, so both are checked. (`keyCode` is deprecated, but it is the only
 * signal Safari gives.)
 */

/** True when the keystroke belongs to an IME composition. */
export function isImeKeystroke(event: KeyboardEvent): boolean {
  return event.isComposing || event.keyCode === 229;
}

/** True for an Enter that should act (submit, move on): Enter, and not an IME confirmation. */
export function isSubmitEnter(event: KeyboardEvent): boolean {
  return event.key === 'Enter' && !isImeKeystroke(event);
}

const EDITABLE_TAGS = new Set(['INPUT', 'TEXTAREA', 'SELECT']);

const WIDGET_ROLE_SELECTOR =
  '[role="slider"], [role="menu"], [role="menuitem"], [role="menuitemcheckbox"], ' +
  '[role="menuitemradio"], [role="listbox"], [role="option"], [role="radiogroup"], ' +
  '[role="textbox"], [role="combobox"], [role="spinbutton"]';

/**
 * Declarative opt-in attribute placed on full-screen listening surfaces (such as Now Playing)
 * rendered inside a dialog so global playback and shell shortcuts remain active while no
 * non-exempt modal dialog or menu is open over them.
 */
export const ALLOW_GLOBAL_SHORTCUTS_ATTR = 'data-mh-allow-global-shortcuts';

const DIALOG_SELECTOR = '[role="dialog"], [role="alertdialog"]';
const NON_EXEMPT_DIALOG_SELECTOR =
  `[role="dialog"]:not([${ALLOW_GLOBAL_SHORTCUTS_ATTR}]), ` +
  `[role="alertdialog"]:not([${ALLOW_GLOBAL_SHORTCUTS_ATTR}])`;
const OPEN_DIALOG_SELECTOR =
  '[role="dialog"][data-state="open"], [role="alertdialog"][data-state="open"]';
const NON_EXEMPT_OPEN_DIALOG_SELECTOR =
  `[role="dialog"][data-state="open"]:not([${ALLOW_GLOBAL_SHORTCUTS_ATTR}]), ` +
  `[role="alertdialog"][data-state="open"]:not([${ALLOW_GLOBAL_SHORTCUTS_ATTR}])`;
const OPEN_MENU_SELECTOR = '[role="menu"][data-state="open"]';

function isExemptDialog(dialog: Element): boolean {
  return (
    typeof dialog.hasAttribute === 'function' && dialog.hasAttribute(ALLOW_GLOBAL_SHORTCUTS_ATTR)
  );
}

/**
 * Elements that claim Space themselves (activating a control, typing a space, adjusting a slider).
 * Shared by the in-app layout and the public share player so Spacebar toggles playback only when
 * no interactive control owns the keystroke.
 */
export const SPACE_OWNERS =
  'a[href], button, input, textarea, select, summary, [contenteditable]:not([contenteditable="false"]), ' +
  '[role="button"], [role="link"], [role="checkbox"], [role="switch"], [role="radio"], [role="tab"], ' +
  '[role="menu"], [role="menuitem"], [role="menuitemcheckbox"], [role="menuitemradio"], [role="option"], ' +
  '[role="slider"], [role="textbox"], [role="combobox"], [role="spinbutton"]';

/**
 * True when an uncaptured Spacebar keydown should toggle audio playback. Rejects repeats,
 * modifier chords, already-handled events (such as VideoWatchTab's capture-phase Space handler),
 * fullscreen elements, interactive controls, and open menus.
 */
export function canTogglePlaybackWithSpace(event: KeyboardEvent): boolean {
  if (event.key !== ' ' || event.defaultPrevented || event.repeat) return false;
  if (event.metaKey || event.ctrlKey || event.altKey || event.shiftKey) return false;
  if (typeof document !== 'undefined' && document.fullscreenElement) return false;
  const target = event.target as TargetLike | null;
  if (target && typeof target.closest === 'function' && target.closest(SPACE_OWNERS)) return false;
  if (typeof document !== 'undefined' && document.querySelector(OPEN_MENU_SELECTOR)) {
    return false;
  }
  return true;
}

export interface CharacterShortcutOptions {
  /** Override the global single-key shortcut preference (defaults to `shortcutPrefs.enabled`). */
  enabled?: boolean;
  /**
   * Element hosting the shortcut surface (for example a video player rendered inside a dialog).
   * Dialogs that contain `owner` do not block the shortcut; dialogs outside or over it still do.
   */
  owner?: Element | null;
  /**
   * When true, dialogs marked with `data-mh-allow-global-shortcuts` (such as Now Playing) do not
   * block the shortcut, while any non-exempt open dialog still blocks it. Defaults to `false` so
   * view-scoped shortcuts (Inbox, Album) stay blocked while Now Playing is open.
   */
  allowExemptDialogs?: boolean;
}

type TargetLike = {
  tagName?: unknown;
  isContentEditable?: unknown;
  closest?: (selector: string) => Element | null;
};

/**
 * Shared guard for global single-character (and Shift+character) shortcuts.
 *
 * Rejects the event when single-key shortcuts are disabled, the event was already handled, it
 * belongs to an IME composition, a non-Shift modifier (`Meta`/`Ctrl`/`Alt`) is held, focus is
 * inside an editable element or interactive widget role, or an open modal dialog or menu owns
 * the keyboard. Non-character keys (Space, Escape, arrows, PageUp/Down, Home/End) should not
 * use this guard so standard navigation keeps working when single-key shortcuts are off.
 */
export function canTriggerCharacterShortcut(
  event: KeyboardEvent,
  options?: CharacterShortcutOptions
): boolean {
  if (!(options?.enabled ?? shortcutPrefs.enabled)) return false;
  if (event.defaultPrevented) return false;
  if (isImeKeystroke(event)) return false;
  if (event.metaKey || event.ctrlKey || event.altKey) return false;

  const owner = options?.owner ?? null;
  const allowExemptDialogs = options?.allowExemptDialogs ?? false;
  const target = event.target as TargetLike | null;
  if (target) {
    const tag = typeof target.tagName === 'string' ? target.tagName.toUpperCase() : '';
    if (EDITABLE_TAGS.has(tag)) return false;
    if (target.isContentEditable) return false;
    if (typeof target.closest === 'function') {
      if (target.closest('[contenteditable]:not([contenteditable="false"])')) return false;
      if (target.closest(WIDGET_ROLE_SELECTOR)) return false;
      const dialog = target.closest(
        allowExemptDialogs ? NON_EXEMPT_DIALOG_SELECTOR : DIALOG_SELECTOR
      );
      if (
        dialog &&
        !(allowExemptDialogs && isExemptDialog(dialog)) &&
        (!owner || !dialog.contains(owner))
      ) {
        return false;
      }
    }
  }

  if (typeof document !== 'undefined') {
    if (document.querySelector(OPEN_MENU_SELECTOR)) {
      return false;
    }
    if (owner || allowExemptDialogs) {
      if (typeof document.querySelectorAll === 'function') {
        for (const dialog of document.querySelectorAll(OPEN_DIALOG_SELECTOR)) {
          if (allowExemptDialogs && isExemptDialog(dialog)) continue;
          if (owner && dialog.contains(owner)) continue;
          return false;
        }
      } else if (
        document.querySelector(
          allowExemptDialogs ? NON_EXEMPT_OPEN_DIALOG_SELECTOR : OPEN_DIALOG_SELECTOR
        )
      ) {
        return false;
      }
    } else if (document.querySelector(OPEN_DIALOG_SELECTOR)) {
      return false;
    }
  }

  return true;
}

export type GlobalPlaybackShortcutAction =
  | 'nextTrack'
  | 'previousTrack'
  | 'seekBackward'
  | 'seekForward'
  | 'toggleMute'
  | 'toggleShuffle'
  | 'cycleRepeat'
  | 'volumeUp'
  | 'volumeDown'
  | 'openSearch'
  | 'toggleShortcutHelp';

/**
 * Resolves a window-level `keydown` event to a global playback or app-shell shortcut action.
 *
 * - `Cmd/Ctrl+/` (and `Cmd/Ctrl+?`) toggles the shortcut help modal even when single-key shortcuts
 *   are disabled or when the help dialog is already open.
 * - `Shift+ArrowUp` / `Shift+ArrowDown` adjust volume even when single-key shortcuts are disabled
 *   (non-character keys stay active under WCAG 2.2 SC 2.1.4), while still deferring to editable
 *   elements, widget roles, open dialogs, open menus, IME compositions, and already-handled events.
 * - Single-character shortcuts (`N`, `P`, `J`, `L`, `M`, `Shift+S`, `R`, `/`, `?`) are gated by
 *   `canTriggerCharacterShortcut`.
 * - Key repeat (`event.repeat`) is suppressed on discrete toggles/triggers and allowed on
 *   continuous seek (`J`, `L`) and volume (`Shift+ArrowUp/Down`) steps.
 */
export function resolveGlobalPlaybackShortcut(
  event: KeyboardEvent,
  options?: CharacterShortcutOptions
): GlobalPlaybackShortcutAction | null {
  if (event.defaultPrevented || isImeKeystroke(event)) return null;

  if ((event.metaKey || event.ctrlKey) && !event.altKey) {
    if (event.key === '/' || event.key === '?') {
      return event.repeat ? null : 'toggleShortcutHelp';
    }
    return null;
  }

  const resolvedOptions: CharacterShortcutOptions = {
    allowExemptDialogs: true,
    ...options
  };

  if (event.shiftKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
    if (!canTriggerCharacterShortcut(event, { ...resolvedOptions, enabled: true })) return null;
    return event.key === 'ArrowUp' ? 'volumeUp' : 'volumeDown';
  }

  if (!canTriggerCharacterShortcut(event, resolvedOptions)) return null;

  if (event.key === '?') {
    return event.repeat ? null : 'toggleShortcutHelp';
  }
  if (!event.shiftKey && event.key === '/') {
    return event.repeat ? null : 'openSearch';
  }

  const key = event.key.toLowerCase();
  if (event.shiftKey) {
    if (key === 's') return event.repeat ? null : 'toggleShuffle';
    return null;
  }

  switch (key) {
    case 'n':
      return event.repeat ? null : 'nextTrack';
    case 'p':
      return event.repeat ? null : 'previousTrack';
    case 'j':
      return 'seekBackward';
    case 'l':
      return 'seekForward';
    case 'm':
      return event.repeat ? null : 'toggleMute';
    case 'r':
      return event.repeat ? null : 'cycleRepeat';
    default:
      return null;
  }
}

type NavigatorWithUserAgentData = Navigator & {
  userAgentData?: {
    platform?: string;
  };
};

const APPLE_UADATA_PLATFORM = /mac|ios|iphone|ipad|ipod/i;
const APPLE_USER_AGENT = /\b(Macintosh|Mac OS X|iPhone|iPad|iPod)\b/i;

/**
 * True when the current client is an Apple platform (macOS, iOS, or iPadOS) so shortcut hints can
 * show `⌘` instead of `Ctrl`. Prefers `navigator.userAgentData.platform` when available and
 * non-empty, falling back to `navigator.userAgent` (which also covers Safari, Firefox, and iPadOS
 * desktop-mode user agents reporting `Macintosh`). Returns `false` during SSR.
 */
export function isApplePlatform(): boolean {
  if (typeof navigator === 'undefined') return false;
  const platform = (navigator as NavigatorWithUserAgentData).userAgentData?.platform?.trim();
  if (platform) return APPLE_UADATA_PLATFORM.test(platform);
  return APPLE_USER_AGENT.test(navigator.userAgent ?? '');
}
