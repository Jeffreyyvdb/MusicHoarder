/**
 * The bits-ui DropdownMenu drawn as liquid-glass-svelte's popup glass under the Glass theme: the
 * list swells out of its trigger on a neck, the items come in one after another, and closing plays
 * it backwards. The menu's Root, Trigger, Content and SubContent (components/ui/dropdown-menu) call
 * the library's menu adapter through here; with the theme off, or without WebGL2, none of them
 * changes a byte of what the menu renders.
 */
import { getContext, setContext } from 'svelte';
import type { Attachment } from 'svelte/attachments';
import type { GlassMenuAdapter } from 'liquid-glass-svelte';
import { glassLibrary } from './glass.svelte.ts';

/**
 * A menu's glass, for its trigger and its content. `current` is null until the library is loaded:
 * GlassMenuProvider.svelte fills it in, which may be long after the menu was mounted (the account
 * menu holds the theme's own switch).
 */
export type GlassMenu = { current: GlassMenuAdapter | null };

const KEY = Symbol('mh-glass-menu');

/** In the menu's root: what its trigger and its content share. */
export function provideGlassMenu(): GlassMenu {
  let current = $state.raw<GlassMenuAdapter | null>(null);
  return setContext<GlassMenu>(KEY, {
    get current() {
      return current;
    },
    set current(menu) {
      current = menu;
    }
  });
}

export function useGlassMenu(): GlassMenu | undefined {
  return getContext<GlassMenu | undefined>(KEY);
}

/** On the trigger: the popup's glass is drawn on it, as one body with the list. */
export function glassMenuAnchor(menu: GlassMenu | undefined): Attachment<HTMLElement> {
  return (el) => (menu?.current ? glassLibrary()?.glassMenuAnchor(menu.current)(el) : undefined);
}

/** On a submenu's content, or a menu opened at a point: a pane like the menu's. */
export function glassSubMenu(menu: GlassMenu | undefined): Attachment<HTMLElement> {
  return (el) => (menu?.current ? glassLibrary()?.glassSubMenu(menu.current)(el) : undefined);
}
