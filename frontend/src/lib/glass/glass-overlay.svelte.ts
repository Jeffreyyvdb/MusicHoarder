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
import {
  followGlass,
  glass,
  SURFACE_CARD,
  type GlassLayerProps,
  type GlassOptics
} from 'liquid-glass-svelte';
import { glassActive } from './glass-mode.svelte.ts';

/**
 * GlassDialog's pane: a GlassCard in the glass of every surface that opens over the page
 * (SURFACE_CARD: a 60% tint, white or black, a 10.25 px frost, a 0.3 px line). The library exports
 * neither GlassCard's own optics (a radial bend, no light, no shadow) nor the pane's, so the card's
 * are written out here from GlassCard.svelte at the pinned commit; the pane's are SURFACE_CARD.
 */
const PANE_OPTICS: GlassOptics = {
  bendMode: 'radial',
  outlineColor: '#000000',
  outlineAlpha: 0,
  outlineWidth: 0.1,
  refraction: 1,
  dispersion: 0,
  magnify: 0,
  light: 0,
  cursorLight: false,
  shadow: 0,
  ...SURFACE_CARD.optics,
  dark: {
    tint: SURFACE_CARD.tint,
    outlineColor: '#000000',
    outlineAlpha: 0.17,
    ...SURFACE_CARD.optics.dark
  }
};

const PANE: GlassLayerProps = {
  material: 'clear',
  tint: SURFACE_CARD.tint,
  blur: SURFACE_CARD.blur,
  swell: false,
  pull: false,
  optics: PANE_OPTICS
};

/**
 * A toast travels over a page that stays still (in as it arrives, back as a newer one comes, apart
 * as the stack opens, aside under a swipe), so its picture of the page has the room around it that
 * the library's GlassToast gives its own (SLACK in glass-toast.svelte.ts).
 */
const TOAST: GlassLayerProps = { ...PANE, slack: { x: 96, y: 240, fixedWidth: true } };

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

/** Leaves an element out of every glass's picture of the page while the theme is on. */
export function glassSkip(): Attachment<HTMLElement> {
  return (el) => {
    if (!glassActive()) return;
    el.setAttribute('data-glass-skip', '');
    return () => el.removeAttribute('data-glass-skip');
  };
}

/**
 * On a dialog's or an alert's content: the pane's glass. Command-Period cancels, as it does an
 * alert on Apple platforms: it is Escape, which bits-ui listens for on the document.
 */
export function glassPane(): Attachment<HTMLElement> {
  return (el) => {
    if (!glassActive()) return;
    const undo = glass(PANE)(el);
    el.setAttribute('data-glass-skip', '');
    const cancel = (event: KeyboardEvent) => {
      if (!event.metaKey || event.key !== '.') return;
      event.preventDefault();
      el.dispatchEvent(
        new KeyboardEvent('keydown', {
          key: 'Escape',
          code: 'Escape',
          bubbles: true,
          cancelable: true
        })
      );
    };
    el.addEventListener('keydown', cancel);
    return () => {
      el.removeEventListener('keydown', cancel);
      el.removeAttribute('data-glass-skip');
      undo?.();
    };
  };
}

/**
 * On a bottom sheet's content. On a phone the sheet travels: it slides up from the bottom of the
 * screen, follows a finger that drags it down, springs back or slides away. CSS moves it, which
 * tells its glass nothing, so while it moves the glass follows it (`followGlass`, which does
 * nothing without WebGL2) and pictures the page where the sheet now is. (Room in the picture, as a
 * toast has, saves nothing here: the tab bar and the MiniPlayer are pinned to the screen under the
 * sheet, and glass over a pinned element pictures the page again as it moves anyway.) As a centred
 * dialog it only grows and fades about its middle, as the pane does.
 */
export function glassSheet(compact: () => boolean): Attachment<HTMLElement> {
  return (el) => {
    if (!glassActive()) return;
    const undo = glass(PANE)(el);
    el.setAttribute('data-glass-skip', '');
    const follow = () => followGlass(el);
    const drag = (event: PointerEvent) => event.buttons && follow();
    if (compact()) {
      el.addEventListener('animationstart', follow);
      el.addEventListener('transitionrun', follow);
      el.addEventListener('pointerdown', follow);
      el.addEventListener('pointermove', drag);
    }
    return () => {
      el.removeEventListener('animationstart', follow);
      el.removeEventListener('transitionrun', follow);
      el.removeEventListener('pointerdown', follow);
      el.removeEventListener('pointermove', drag);
      el.removeAttribute('data-glass-skip');
      undo?.();
    };
  };
}

/** The toasts that show: Sonner keeps the rest of its queue mounted, unseen, and they need no glass. */
const SHOWN_TOAST = '[data-sonner-toast]:not([data-visible=false])';

/**
 * On Sonner's list (`<Toaster {@attach glassToasts()}>`: Sonner spreads what it is not given by
 * name onto each `<ol>`): every toast that shows is glass for as long as it does. Sonner moves its
 * toasts with CSS (the stack's transitions, a swipe), which tells their glass nothing, so while
 * anything in the list moves, the glass follows its host (`followGlass`, which does nothing
 * without WebGL2). The list is left out of the page's picture: a dialog under it does not frost it in.
 */
export function glassToasts(): Attachment<HTMLOListElement> {
  return (list) => {
    if (!glassActive()) return;
    list.setAttribute('data-glass-skip', '');
    const glassed = new Map<Element, () => void>();
    const sync = () => {
      for (const [toast, undo] of glassed) {
        if (toast.parentElement === list && toast.matches(SHOWN_TOAST)) continue;
        undo();
        glassed.delete(toast);
      }
      for (const toast of list.querySelectorAll<HTMLElement>(`:scope > ${SHOWN_TOAST}`)) {
        if (glassed.has(toast)) continue;
        glassed.set(
          toast,
          $effect.root(() => glass(TOAST)(toast))
        );
      }
      follow();
    };
    const follow = () => followGlass(list);
    const drag = (event: PointerEvent) => event.buttons && follow();
    const watch = new MutationObserver(sync);
    watch.observe(list, { childList: true, subtree: true, attributeFilter: ['data-visible'] });
    sync();
    list.addEventListener('transitionrun', follow);
    list.addEventListener('pointerdown', follow);
    list.addEventListener('pointermove', drag);
    return () => {
      watch.disconnect();
      list.removeEventListener('transitionrun', follow);
      list.removeEventListener('pointerdown', follow);
      list.removeEventListener('pointermove', drag);
      for (const undo of glassed.values()) undo();
      list.removeAttribute('data-glass-skip');
    };
  };
}
