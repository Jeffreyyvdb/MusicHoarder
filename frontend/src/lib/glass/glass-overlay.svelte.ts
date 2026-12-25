/**
 * The app's overlays under the Glass theme: dialogs, alert dialogs, bottom sheets and the command
 * palette are a pane of liquid-glass-svelte's GlassDialog glass, and Sonner's toasts are glass
 * toasts. Each component (components/ui/dialog, alert-dialog, bottom-sheet, sonner, and
 * CommandPalette) asks for it here; with the theme off what they render is unchanged but for
 * Svelte's empty comment anchors.
 *
 * The pane is the bits-ui content element itself, so bits-ui's open and close animations stay on
 * the element it waits on before it unmounts (it reads `getAnimations()` off that element only). The
 * glass draws a little past the pane's edge, so a pane is never a scroll box: what scrolls is a body
 * inside it. Everything that opens over the page, and the dim behind it, is left out of the glass's
 * picture of the page (`data-glass-skip`), as the library's own dialog and toaster are.
 */
import type { Attachment } from 'svelte/attachments';
import { glassActive } from './glass-mode.svelte.ts';
import { glassLibrary } from './glass.svelte.ts';

/** Whether the overlays are glass: for the classes a pane changes while they are. */
export const glassOverlay = {
  get on(): boolean {
    return glassActive();
  }
};

/**
 * A pane's classes under the theme. Its own fill, ring and shadow stay as the look before the
 * glass draws, and for good without WebGL2; once it draws, the library drops them. Text follows
 * the glass's tone, as the glass menu's does.
 */
export const PANE_CLASS =
  'overflow-visible! rounded-3xl data-[glass-tone=dark]:text-white data-[glass-tone=light]:text-neutral-900';

/** What scrolls in a pane, in the pane's corners. */
export const PANE_BODY_CLASS = 'min-h-0 overflow-y-auto overscroll-contain rounded-[inherit]';

/**
 * The pane's shadow, under its glass: the library drops the pane's own box-shadow once the glass
 * draws, and an outer box-shadow never paints inside its own box. GlassDialog's two layers.
 */
export const PANE_SHADOW_CLASS =
  'pointer-events-none absolute inset-0 -z-[3] rounded-[inherit] shadow-[0_28px_70px_rgb(0_0_0/0.16),0_16px_36px_rgb(0_0_0/0.08)]';

type Library = NonNullable<ReturnType<typeof glassLibrary>>;

/** Nothing while the theme is off; what `make` attaches while it is on, from when the library is here. */
function whileOn<E extends HTMLElement = HTMLElement>(
  make: (library: Library) => Attachment<E>
): Attachment<E> {
  return (el) => {
    const library = glassActive() ? glassLibrary() : undefined;
    return library && make(library)(el);
  };
}

/** Leaves an element out of every glass's picture of the page while the theme is on. */
export function glassSkip(): Attachment<HTMLElement> {
  return whileOn((library) => library.glassSkip());
}

/**
 * A pane leaves the floating bars it covers (the tab bar, the MiniPlayer) out of its picture: they
 * are words and icons of their own, and on a phone they were a ghost behind a sheet's text.
 */
const pane = (library: Library) => ({ ...library.GLASS_PANE, except: '.mh-chrome' });

/** On a dialog's or an alert's content: the library's pane (GlassDialog's glass); Command-Period cancels. */
export function glassPane(): Attachment<HTMLElement> {
  return whileOn((library) => library.glassPane(pane(library)));
}

/** On a bottom sheet's content: the pane, following the sheet while it slides or is dragged on a phone. */
export function glassSheet(compact: () => boolean): Attachment<HTMLElement> {
  return whileOn((library) => library.glassSheet(compact, pane(library)));
}

/** On Sonner's list: every toast that shows is a glass toast for as long as it does. */
export function glassToasts(): Attachment<HTMLOListElement> {
  return whileOn((library) => library.glassToastList());
}
