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
 * And it is the app's look only: the public pages (a share link, the login page) keep their own, for
 * someone who has it on as well, and so does every page where WebGL2 does not run.
 *
 * Like the hardware skin it marks `<html>` (`data-mh-glass`), app.html does the same before the
 * first frame, and components never read the flag: they ask for glass through `glassSurface`
 * (glass.svelte.ts), which is a no-op while the theme is off.
 */
import { MediaQuery } from 'svelte/reactivity';
import { hardwareMode } from '#lib/hardware/hardware-mode.svelte.ts';
import { webgl2Works } from './webgl2.ts';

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
let routeId: () => string | null = () => '/(app)';
let opaque: MediaQuery | undefined;

function wantsOpaque(): boolean {
  if (typeof window === 'undefined') return false;
  opaque ??= new MediaQuery(GLASS_OPAQUE_QUERY, false);
  return opaque.current;
}

/** The signed-in app, and the probes' own pages (`vite dev` only). */
function onAppRoute(): boolean {
  return /^\/(?:\(app\)|dev)(?:\/|$)/.test(routeId() ?? '');
}

function isActive(): boolean {
  return enabled && onAppRoute() && !hardwareMode.active && !wantsOpaque() && webgl2Works();
}

const FIELDS = 'input, textarea';

type KeptField = {
  field: HTMLInputElement | HTMLTextAreaElement;
  index: number;
  start: number | null;
  end: number | null;
  direction: 'forward' | 'backward' | 'none' | null;
};

/**
 * Switching the theme swaps a field's wrapper, or a dialog's body, for the other look's, and with
 * it the native field: the one being typed in is noted first, by its place among the page's fields
 * (a swap moves none of them)...
 */
function keepField(): KeptField | null {
  const field = document.activeElement;
  if (!(field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement)) return null;
  const index = [...document.querySelectorAll(FIELDS)].indexOf(field);
  let start: number | null = null;
  let end: number | null = null;
  let direction: KeptField['direction'] = null;
  try {
    start = field.selectionStart;
    end = field.selectionEnd;
    direction = field.selectionDirection;
  } catch {
    // A field type with no selection (a checkbox, a range).
  }
  return { field, index, start, end, direction };
}

/** ...and its replacement takes the focus and the selection back. */
function restoreField(kept: KeptField | null): void {
  if (!kept || kept.field.isConnected) return;
  const field = document.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>(FIELDS)[
    kept.index
  ];
  if (!field || field.tagName !== kept.field.tagName || field.value !== kept.field.value) return;
  field.focus({ preventScroll: true });
  if (kept.start === null || kept.end === null) return;
  try {
    field.setSelectionRange(kept.start, kept.end, kept.direction ?? undefined);
  } catch {
    // As above.
  }
}

/** Called synchronously where the switch happens, before Svelte swaps anything. */
function keepFocusAcrossSwitch(): void {
  if (typeof document === 'undefined') return;
  const kept = keepField();
  // After the task, not the next microtask: a system setting reaches the MediaQuery through a
  // listener of its own that runs after this one, and Svelte swaps the field once that has run.
  if (kept) setTimeout(() => restoreField(kept), 0);
}

export const glassMode = {
  /** The user's own switch (the Appearance menu shows it). */
  get enabled(): boolean {
    return enabled;
  },
  /** Whether glass is drawn: switched on, on a page of the app, the hardware skin not showing, no system setting asking for opaque controls, and WebGL2 running. */
  get active(): boolean {
    return isActive();
  },
  /**
   * Read the stored switch and keep `<html>` in step with it and with the hardware skin, for the
   * life of the page. The root layout calls it once, with the route the page is on.
   */
  init(route: () => string | null): void {
    if (initialised || typeof document === 'undefined') return;
    initialised = true;
    routeId = route;
    enabled = read();
    // Registered before the MediaQuery's own listener, so the field is noted before the switch.
    matchMedia(GLASS_OPAQUE_QUERY).addEventListener('change', keepFocusAcrossSwitch);
    $effect.root(() => {
      $effect(() => {
        document.documentElement.toggleAttribute('data-mh-glass', isActive());
      });
    });
  },
  setEnabled(on: boolean): void {
    if (on !== enabled) keepFocusAcrossSwitch();
    enabled = on;
    write(on);
  }
};

/** For glass.svelte.ts: the one question a surface asks, without importing the switch itself. */
export function glassActive(): boolean {
  return isActive();
}
