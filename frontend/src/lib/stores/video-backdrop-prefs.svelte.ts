/**
 * Video-backdrop preference — whether the full-screen player replaces the blurred
 * ambient artwork with the song's muted music video (when one is attached). Default
 * ON: the costly gate is server-side (whether a clip was downloaded at all); showing
 * an already-downloaded video is cheap. Module-level reactive state mirrored to
 * localStorage (`mh:` prefix convention, see album-view-prefs).
 */

import { readFlag, writeFlag } from '#lib/stored-flag.ts';

const STORAGE_KEY = 'mh:video-backdrop';

let enabled = $state(readFlag(STORAGE_KEY, true));

export const videoBackdropPrefs = {
  get enabled() {
    return enabled;
  },
  setEnabled(value: boolean) {
    if (enabled === value) return;
    enabled = value;
    writeFlag(STORAGE_KEY, value);
  }
};
