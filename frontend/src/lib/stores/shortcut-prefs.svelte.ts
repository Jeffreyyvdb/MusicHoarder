/**
 * Single-key shortcut preference — whether single-character shortcuts (video player K/F/I/M,
 * inbox review ⇧A/S/⇧R, album view H) are active. Default ON so existing keyboard workflows stay
 * intact, with an instant client-side off switch for speech-input and motor-impaired users
 * (WCAG 2.2 SC 2.1.4). Module-level reactive state mirrored to localStorage (`mh:` prefix
 * convention, see video-backdrop-prefs) and synced across open tabs via the `storage` event.
 */

export const SHORTCUT_PREFS_STORAGE_KEY = 'mh:character-shortcuts';

function readPersisted(): boolean {
  if (typeof window === 'undefined') return true;
  try {
    return window.localStorage.getItem(SHORTCUT_PREFS_STORAGE_KEY) !== '0';
  } catch {
    return true;
  }
}

function persist(value: boolean): void {
  if (typeof window === 'undefined') return;
  try {
    window.localStorage.setItem(SHORTCUT_PREFS_STORAGE_KEY, value ? '1' : '0');
  } catch {
    /* ignore quota / privacy mode errors */
  }
}

let enabled = $state(readPersisted());

// A toggle in another tab shows here at once (the event only fires in the other tabs).
if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
  window.addEventListener('storage', (e) => {
    if (e.key === SHORTCUT_PREFS_STORAGE_KEY) {
      enabled = e.newValue !== '0';
    } else if (e.key === null) {
      enabled = readPersisted();
    }
  });
}

export const shortcutPrefs = {
  get enabled() {
    return enabled;
  },
  setEnabled(value: boolean) {
    if (enabled === value) return;
    enabled = value;
    persist(value);
  },
  toggle() {
    this.setEnabled(!enabled);
  }
};

export type ShortcutPrefs = typeof shortcutPrefs;
