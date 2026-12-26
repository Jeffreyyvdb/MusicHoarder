import { installHaptics } from './haptics.ts';
import { installSound } from './sound.ts';

// MusicHoarder: Safari's Tab-order patch is left out; it retabs every button on the page, not
// just the skin's.
//
// The page-wide behaviors the skin relies on: haptics and sounds. Each listens at
// the document, so they're installed once, however many roots there are.
let installed = false;

function installHardware() {
  if (installed || typeof document === 'undefined') return;
  installed = true;
  installHaptics();
  installSound();
}

export { installHardware };
