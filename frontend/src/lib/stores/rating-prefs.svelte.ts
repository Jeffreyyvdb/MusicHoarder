/**
 * Star-rating preference: whether the 1–5 star controls, the Rating sort and the Rating smart
 * playlist field are shown. Default OFF. It only hides them: ratings already given stay on the
 * server and come back when it is turned on. Module-level reactive state mirrored to localStorage
 * (`mh:` prefix convention, see album-view-prefs).
 */

import { readFlag, writeFlag } from '#lib/stored-flag.ts';

const STORAGE_KEY = 'mh:star-ratings';

let enabled = $state(readFlag(STORAGE_KEY, false));

export const ratingPrefs = {
  get enabled() {
    return enabled;
  },
  setEnabled(value: boolean) {
    if (enabled === value) return;
    enabled = value;
    writeFlag(STORAGE_KEY, value);
  }
};
