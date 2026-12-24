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
 *
 * Button is on every page, the root error page included, which SvelteKit loads up front on the
 * public pages too, so the library is imported only once the theme is on (`glassLibrary`).
 */
import { untrack } from 'svelte';
import type { Attachment } from 'svelte/attachments';
import type { GlassLayerProps } from 'liquid-glass-svelte';
import { glassActive } from './glass-mode.svelte.ts';

export type GlassSurfaceOptions = GlassLayerProps;

/** Every control that opens a menu: the menu's glass is drawn on it, and it has none of its own. */
export const GLASS_MENU_TRIGGER = '[data-slot=dropdown-menu-trigger]';

/**
 * Props for a menu's trigger that is a bare icon rather than a Button: spread on it, the theme's menu
 * grows out of it without putting a glass disc round it, as it does for a ghost Button. Nothing while
 * the theme is off.
 */
export const bareTrigger = () => (glassActive() ? { 'data-variant': 'ghost' } : undefined);

type Engine = typeof import('./glass-engine.ts');
let engine = $state.raw<Engine>();
let loading: Promise<Engine> | undefined;

function load(): Promise<Engine> {
  // A failed load leaves every surface its own look, and the next surface asks again.
  return (loading ??= import('./glass-engine.ts').then(
    (loaded) => (engine = loaded),
    (error: unknown) => {
      loading = undefined;
      throw error;
    }
  ));
}

/**
 * The library, once it is loaded; asking while the theme is on loads it. Reactive: an attachment or
 * a template that found nothing runs again when it arrives, and it stays once it is here.
 */
export function glassLibrary(): Engine | undefined {
  if (!engine && glassActive()) void load().catch(() => {});
  return engine;
}

/**
 * Runs `attach` with the engine in an effect scope of its own: at once once the engine is loaded,
 * else when it arrives (the first glass after the theme is switched on). Returns what undoes it.
 */
export function withEngine(attach: (engine: Engine) => (() => void) | void): () => void {
  const ready = untrack(() => engine);
  if (ready) return $effect.root(() => attach(ready));
  let stop: (() => void) | undefined;
  let gone = false;
  void load().then(
    (loaded) => {
      if (!gone) stop = $effect.root(() => attach(loaded));
    },
    () => {}
  );
  return () => {
    gone = true;
    stop?.();
  };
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
    return withEngine(({ glass, keepFocusRing }) => {
      // The library's `box-shadow: none` on a drawn host would take a Tailwind focus ring with it.
      keepFocusRing();
      return glass(options)(element);
    });
  };
}
