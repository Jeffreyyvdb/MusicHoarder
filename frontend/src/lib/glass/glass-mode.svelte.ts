/**
 * The Glass theme: Liquid Glass UI (liquid-glass-svelte) drawn over the app's own controls. A
 * switch under Appearance, per browser like Appearance itself: `mh:glass` is `on`, or absent/`off`.
 *
 * Glass is a material, not a colour scheme, so it sits beside Light/Dark rather than among them.
 * It also gives way to a system setting for Reduce Transparency or Increase Contrast, as app.css's
 * frosted chrome turns solid under them: the controls keep their own look.
 * It gives way to the hardware skin: with both switched on the hardware skin shows, because each
 * restyles the same surfaces and the two looks do not mix. Turning the hardware skin off brings the
 * glass back without touching this switch.
 *
 * Like the hardware skin it marks `<html>` (`data-mh-glass`), app.html does the same before the
 * first frame, and components never read the flag: they ask for glass through `glassSurface`
 * (glass.ts), which is a no-op while the theme is off.
 */
import { MediaQuery } from 'svelte/reactivity';
import { hardwareMode } from '#lib/hardware/hardware-mode.svelte.ts';

/** Read by app.html before the first frame too; keep the two in step. */
export const GLASS_STORAGE_KEY = 'mh:glass';

function read(): boolean {
  try {
    return localStorage.getItem(GLASS_STORAGE_KEY) === 'on';
  } catch {
    return false;
  }
}

function write(on: boolean): void {
  try {
    localStorage.setItem(GLASS_STORAGE_KEY, on ? 'on' : 'off');
  } catch {
    // Storage blocked (a private window): the theme lasts this page only.
  }
}

/** Read by app.html before the first frame too; keep the two in step. */
export const GLASS_OPAQUE_QUERY =
  '(prefers-reduced-transparency: reduce), (prefers-contrast: more)';

let enabled = $state(false);
let initialised = false;
let opaque: MediaQuery | undefined;

function wantsOpaque(): boolean {
  if (typeof window === 'undefined') return false;
  opaque ??= new MediaQuery(GLASS_OPAQUE_QUERY, false);
  return opaque.current;
}

function isActive(): boolean {
  return enabled && !hardwareMode.active && !wantsOpaque();
}

export const glassMode = {
  /** The user's own switch (the Appearance menu shows it). */
  get enabled(): boolean {
    return enabled;
  },
  /** Whether glass is drawn: switched on, the hardware skin not showing, and no system setting asking for opaque controls. */
  get active(): boolean {
    return isActive();
  },
  /**
   * Read the stored switch and keep `<html>` in step with it and with the hardware skin, for the
   * life of the page. The root layout calls it once.
   */
  init(): void {
    if (initialised || typeof document === 'undefined') return;
    initialised = true;
    enabled = read();
    $effect.root(() => {
      $effect(() => {
        document.documentElement.toggleAttribute('data-mh-glass', isActive());
      });
    });
  },
  setEnabled(on: boolean): void {
    enabled = on;
    write(on);
  }
};

/** For glass.ts: the one question a surface asks, without importing the switch itself. */
export function glassActive(): boolean {
  return isActive();
}
