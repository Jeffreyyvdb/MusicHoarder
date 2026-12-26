// Haptic feedback for the kit's controls, with no library.
//
// - Android and other browsers with the Vibration API: navigator.vibrate.
// - Safari, which has no Vibration API: iOS 18 and later play the system
//   haptic when an <input type="checkbox" switch> is toggled through a
//   label tied to it, including a label clicked from script. (Clicking the
//   input itself toggles it silently.) So there's one hidden switch in a
//   label, and the label is clicked for each tap. The label is inert: a
//   label's click would otherwise move focus to its input, blurring a
//   combobox or closing a popup mid-press, and an inert input can't take
//   focus, while the click still reaches it. iOS only plays the haptic
//   inside a user gesture (a tap's click), so presses are felt but the
//   ticks of a drag aren't.
// - Older iOS has no way to make haptics from a web page; nothing happens.
//
// Presses map to taps by weight: a key is `light`, a primary key `medium`.
// Anything that steps through values, like a tab or a menu item, is `selection`.
// Weight shows only where the Vibration API plays durations; on iOS every tap
// is the switch's one tick.
import { skinActive } from './active.ts';
import { soundFor } from './sound.ts';

type Haptic = 'selection' | 'light' | 'medium';

const patterns: Record<Haptic, number | number[]> = {
  selection: 8,
  light: 12,
  medium: 22
};

const canVibrate = () =>
  typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function';

// Safari 17.4 added the switch; iOS 18 gave it its haptic. Where it's
// missing, the click below does nothing at all.
const hasSwitch = () =>
  typeof HTMLInputElement !== 'undefined' && 'switch' in HTMLInputElement.prototype;

// The hidden switch, set up as iOS expects: a full-size switch inside a
// one-pixel label that clips it, nearly transparent, still in the render
// tree (iOS may skip the haptic for a switch that isn't drawn), and out of
// the way of pointers, focus and assistive technology.
let label: HTMLLabelElement | null = null;
function tapSwitch() {
  if (!label) {
    label = document.createElement('label');
    label.dataset.hapticSwitch = '';
    label.inert = true;
    label.setAttribute('aria-hidden', 'true');
    label.style.cssText =
      'position:fixed;top:0;left:0;width:1px;height:1px;overflow:hidden;opacity:0.01;pointer-events:none';
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.setAttribute('switch', '');
    input.tabIndex = -1;
    label.append(input);
    document.body.append(label);
  }
  label.click();
}

let last = 0;

// Two haptics within 30ms count as one, so a press that also moves a value,
// like clicking a slide switch's stop, is felt once, and a fast drag doesn't
// blur into a buzz, while a steady drag still ticks at every detent.
function haptic(kind: Haptic) {
  if (typeof document === 'undefined' || !skinActive()) return;
  const now = performance.now();
  if (now - last < 30) return;
  last = now;
  // Every haptic also sounds (unless muted): see sound.ts.
  soundFor(kind);
  if (canVibrate()) {
    navigator.vibrate(patterns[kind]);
  } else if (hasSwitch()) {
    // Outside a gesture iOS stays silent, so the switch is left alone.
    if (navigator.userActivation && !navigator.userActivation.isActive) return;
    tapSwitch();
  }
}

// Discrete presses, felt from one listener on the page rather than in each
// part: the first selector the clicked element sits in decides the tap.
const presses: [string, Haptic][] = [
  ['[data-kit="rocker-part"]', 'light'],
  [
    [
      '[role="menuitem"]',
      '[role="menuitemcheckbox"]',
      '[role="menuitemradio"]',
      '[role="option"]',
      '[role="gridcell"]'
    ].join(', '),
    'selection'
  ],
  // MusicHoarder: the app's own controls, so the skin feels like hardware everywhere, not only on
  // the device. (Menu items and options are already covered by their roles above.)
  ['[data-slot="switch"]', 'medium'],
  [
    '[data-slot="segmented-control"] button, [role="tab"], [data-mh-tabbar] > a, [data-mh-nav-item]',
    'selection'
  ],
  ['[data-slot="button"], [data-slot="filter-chip"], [data-slot="grouped-list-row"]', 'light']
];

function installHaptics() {
  document.addEventListener(
    'click',
    (event) => {
      const target = event.target as Element | null;
      if (!target?.closest) return;
      // The hidden switch's own clicks aren't presses.
      if (target.closest('[data-haptic-switch]')) return;
      for (const [selector, kind] of presses) {
        const el = target.closest(selector);
        if (!el) continue;
        if (el.matches(':disabled, [aria-disabled="true"], [data-disabled]')) return;
        haptic(kind);
        return;
      }
    },
    true
  );
}

export { haptic, installHaptics };
export type { Haptic };
