/**
 * Single-key shortcut preference — whether single-character shortcuts (video player K/F/I/M,
 * inbox review ⇧A/S/⇧R, album view H) are active. Default ON so existing keyboard workflows stay
 * intact, with an instant client-side off switch for speech-input and motor-impaired users
 * (WCAG 2.2 SC 2.1.4). Module-level reactive state mirrored to localStorage (`mh:` prefix
 * convention, see video-backdrop-prefs) and synced across open tabs via the `storage` event.
 */

import { readFlag, writeFlag } from '#lib/stored-flag.ts';

export const SHORTCUT_PREFS_STORAGE_KEY = 'mh:character-shortcuts';

let enabled = $state(readFlag(SHORTCUT_PREFS_STORAGE_KEY, true));

// A toggle in another tab shows here at once (the event only fires in the other tabs).
if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
  window.addEventListener('storage', (e) => {
    if (e.key === SHORTCUT_PREFS_STORAGE_KEY) {
      enabled = e.newValue !== '0';
    } else if (e.key === null) {
      enabled = readFlag(SHORTCUT_PREFS_STORAGE_KEY, true);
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
    writeFlag(SHORTCUT_PREFS_STORAGE_KEY, value);
  }
};
