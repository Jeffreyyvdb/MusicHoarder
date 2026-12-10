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
import { glass, type GlassLayerProps } from 'liquid-glass-svelte';
import { glassActive } from './glass-mode.svelte.ts';

export type GlassSurfaceOptions = GlassLayerProps;

/** Glass on this element while the theme is on; switching the theme adds or removes it live. */
export function glassSurface(
  options: GlassSurfaceOptions | (() => GlassSurfaceOptions) = {}
): Attachment<HTMLElement> {
  return (element) => (glassActive() ? glass(options)(element) : undefined);
}
