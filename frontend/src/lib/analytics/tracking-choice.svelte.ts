import {
  analyticsAvailable,
  followStoredChoice,
  OPT_IN_KEY,
  OPT_OUT_KEY,
  setTrackingAllowed,
  trackingAllowed
} from './umami.ts';

/** This browser's analytics switch, for the settings and the privacy page. */
let allowed = $state(trackingAllowed());

if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
  // Switched in another tab.
  window.addEventListener('storage', (e) => {
    if (e.key !== OPT_OUT_KEY && e.key !== OPT_IN_KEY && e.key !== null) return;
    followStoredChoice();
    allowed = trackingAllowed();
  });
}

export const trackingChoice = {
  /** False where the instance has no analytics: there is nothing to switch. */
  get available() {
    return analyticsAvailable();
  },
  get allowed() {
    return allowed;
  },
  set(value: boolean) {
    setTrackingAllowed(value);
    allowed = trackingAllowed();
  }
};
