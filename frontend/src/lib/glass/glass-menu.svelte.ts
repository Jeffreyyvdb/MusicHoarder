/**
 * The bits-ui DropdownMenu drawn as liquid-glass-svelte's popup glass under the Glass theme: the
 * list swells out of its trigger on a neck, the items come in one after another, and closing plays
 * it backwards. The menu's Root, Trigger, Content and SubContent (components/ui/dropdown-menu) call
 * the library's menu adapter through here; with the theme off, or without WebGL2, none of them
 * changes a byte of what the menu renders.
 */
import { provideGlassMenu as provide } from 'liquid-glass-svelte';
import { glassActive } from './glass-mode.svelte.ts';

export {
  glassMenuAnchor,
  glassMenuContent,
  glassSubMenu,
  useGlassMenu,
  type GlassMenuAdapter as GlassMenu
} from 'liquid-glass-svelte';

/** The menu root: one glass popup shared by its trigger and its content, while the theme is on. */
export function provideGlassMenu(): void {
  provide({ enabled: glassActive });
}
