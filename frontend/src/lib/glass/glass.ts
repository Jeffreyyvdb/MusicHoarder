/**
 * How a surface asks for Liquid Glass: `{@attach glassSurface({ material: 'clear' })}` on the
 * element that is the surface (a button, a bar, a sheet). While the Glass theme is off it does
 * nothing at all; switched on, liquid-glass-svelte puts its canvas in as the element's first child
 * and draws the glass behind the element's own content, which stays exactly as it was. That is the
 * hardware skin's contract (hardware/README.md) in attachment form: the theme may dress an element,
 * never re-render or remove it.
 *
 * The element keeps its own CSS look until the first glass frame is drawn, and for good without
 * WebGL2; then the library drops its background, border and shadow (`[data-glass-ready]`).
 */
import type { Attachment } from 'svelte/attachments';
import { glass, injectGlassCss, type GlassLayerProps } from 'liquid-glass-svelte';
import { glassActive } from './glass-mode.svelte.ts';
import { GLASS_MENU_TRIGGER } from './glass-menu.svelte.ts';

export type GlassSurfaceOptions = GlassLayerProps;

/**
 * A Tailwind focus ring is a box-shadow, so the library's `box-shadow: none` on a drawn host takes
 * the keyboard focus indicator with it. This gives a focused host (or one holding the focus, as the
 * chat composer rings round its textarea) back the ring its own classes ask for, and nothing else:
 * its drop shadow stays dropped. Fields draw their ring themselves (field.svelte.ts).
 */
const FOCUS_RING_CSS = `[data-glass-ready]:not([data-mh-glass-field]):is(:focus-visible,:has(:focus-visible)){box-shadow:var(--tw-ring-offset-shadow,0 0 #0000),var(--tw-ring-shadow,0 0 #0000)!important}`;

export function keepGlassFocusRing(): void {
  injectGlassCss('mh-glass-focus-ring', FOCUS_RING_CSS);
}

/**
 * Glass on this element while the theme is on; switching the theme adds or removes it live. A
 * control that opens a menu (a Button as a menu trigger) gets none: the menu's popup draws its
 * glass, as one body with the list, and a second canvas would draw a second button under it.
 */
export function glassSurface(
  options: GlassSurfaceOptions | (() => GlassSurfaceOptions) = {}
): Attachment<HTMLElement> {
  return (element) => {
    if (!glassActive() || element.matches(GLASS_MENU_TRIGGER)) return;
    keepGlassFocusRing();
    return glass(options)(element);
  };
}
