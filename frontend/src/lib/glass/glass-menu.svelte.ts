/**
 * The bits-ui DropdownMenu drawn as liquid-glass-svelte's popup glass under the Glass theme: the
 * list swells out of its trigger on a neck, the items come in one after another, and closing plays
 * it backwards. The menu's Root, Trigger, Content and SubContent (components/ui/dropdown-menu) call
 * the helpers here; with the theme off none of them changes a byte of what the menu renders.
 *
 * The library's popup reads UI SDK's state off the popup content, and bits-ui writes a different
 * dialect, so this adapter translates:
 * - the Content writes `data-open` / `data-closed` from bits-ui's `data-state` (bits-ui already
 *   writes `data-starting-style`, `data-ending-style` and `data-side`);
 * - bits-ui keeps closing content mounted only for animations on the content element itself
 *   (`getAnimations()` without `subtree`), so the content runs a hold of its own while it closes and
 *   finishes it the moment the library releases its `data-glass-hold` span. If the engine is lost
 *   later, the content fades itself out instead, so bits-ui waits for the frosted list's fade;
 * - checkbox and radio items, labels and separators are marked `data-glass-item`, the library's
 *   own marker, so they arrive in the queue with the menu items.
 */
import { getContext, setContext } from 'svelte';
import type { Attachment } from 'svelte/attachments';
import {
  createGlassPopup,
  ensureGlassStyles,
  glass,
  glassPopupAnchor,
  injectGlassCss,
  GLASS_POPUP_CSS,
  SURFACE_CARD,
  type GlassPopup
} from 'liquid-glass-svelte';
import { glassActive } from './glass-mode.svelte.ts';

const ADAPTER_CSS = `
[data-mh-glass-menu]:not([data-glass-off])[data-ending-style]{animation:mh-glass-hold 60s linear forwards}
[data-mh-glass-menu][data-glass-off][data-ending-style]{animation:mh-glass-fade .16s ease forwards}
@keyframes mh-glass-hold{from,to{opacity:1}}
@keyframes mh-glass-fade{to{opacity:0}}
@media (prefers-reduced-motion:reduce){[data-mh-glass-menu]:not([data-glass-off])[data-ending-style]{animation:none}}
@layer components{:where([data-mh-glass-bare]){position:relative;isolation:isolate}}
[data-mh-glass-bare]>canvas:first-child{transition:opacity .2s}
[data-mh-glass-bare]:not([data-mh-glass-out])>canvas:first-child{opacity:0}
[data-mh-glass-bare][data-mh-glass-out]{background:transparent!important}
`;

/** What arrives in the queue besides `menuitem`s, which the library queues by their role. */
const QUEUED = [
  '[role=menuitemcheckbox]',
  '[role=menuitemradio]',
  '[role=separator]',
  '[data-slot=dropdown-menu-label]',
  '[data-slot=dropdown-menu-group-heading]'
]
  .map((s) => `${s}:not([data-glass-item])`)
  .join(',');

/**
 * A trigger with no surface of its own (a ghost or link Button: a ⋯ in a row, an icon in a
 * toolbar) stays as it is at rest. Its glass shows only while its menu is out, to carry the list
 * out of it and back: a row's ⋯ is not mounted as a menu until first opened, so glass at rest would
 * leave the rows opened once wearing glass and the rest not.
 */
const BARE_TRIGGER = '[data-variant=ghost],[data-variant=link]';

/** Each popup's trigger, for its content to mark while it is out. */
const anchors = new WeakMap<GlassPopup, HTMLElement>();

export type GlassMenu = { readonly popup: GlassPopup; readonly on: boolean };

let webgl2: boolean | undefined;
/**
 * Whether WebGL2 starts here (a blocklisted GPU has the API and no context). Without it a menu
 * keeps the app's own look, as every other surface does, rather than the library's frosted one.
 */
function hasWebGL2(): boolean {
  if (webgl2 !== undefined) return webgl2;
  const gl = document.createElement('canvas').getContext('webgl2');
  gl?.getExtension('WEBGL_lose_context')?.loseContext();
  return (webgl2 = !!gl);
}

const KEY = Symbol('mh-glass-menu');

/** The menu root: one glass popup shared by its trigger and its content. */
export function provideGlassMenu(): void {
  const popup = createGlassPopup();
  setContext<GlassMenu>(KEY, {
    get popup() {
      return popup.current;
    },
    get on() {
      return glassActive() && hasWebGL2();
    }
  });
}

export function useGlassMenu(): GlassMenu | null {
  return getContext<GlassMenu | undefined>(KEY) ?? null;
}

function styles(): void {
  ensureGlassStyles();
  injectGlassCss('liquid-glass-popup', GLASS_POPUP_CSS);
  injectGlassCss('mh-glass-menu', ADAPTER_CSS);
}

/**
 * On the trigger, whatever element the caller renders: the library's anchor attachment puts the
 * popup's canvas in as its first child, and the element becomes the glass host.
 */
export function glassMenuAnchor(menu: GlassMenu | null): Attachment<HTMLElement> {
  return (el) => {
    if (!menu?.on) return;
    const popup = menu.popup;
    styles();
    // (`data-glass-host` drops the host's own fill, hover included, once the glass has drawn.)
    const mark = el.matches(BARE_TRIGGER) ? 'data-mh-glass-bare' : 'data-glass-host';
    const marked = el.hasAttribute(mark);
    if (!marked) el.setAttribute(mark, '');
    anchors.set(popup, el);
    const detach = glassPopupAnchor(popup)(el);
    return () => {
      detach?.();
      anchors.delete(popup);
      if (!marked) el.removeAttribute(mark);
    };
  };
}

/**
 * On the glass content element: the close hold, the other items in the queue, and its trigger
 * marked as out (`data-mh-glass-out`) for as long as the content is mounted.
 */
export function glassMenuContent(menu: GlassMenu): Attachment<HTMLElement> {
  return (el) => {
    styles();
    const anchor = anchors.get(menu.popup);
    anchor?.setAttribute('data-mh-glass-out', '');
    const finishOwn = (event: Event) => {
      if (!(event.target instanceof Element) || !event.target.matches('[data-glass-hold]')) return;
      for (const animation of el.getAnimations()) animation.finish();
    };
    const mark = () => {
      for (const item of el.querySelectorAll(QUEUED)) item.setAttribute('data-glass-item', '');
    };
    mark();
    const watch = new MutationObserver(mark);
    watch.observe(el, { childList: true, subtree: true });
    el.addEventListener('animationend', finishOwn);
    el.addEventListener('animationcancel', finishOwn);
    return () => {
      anchor?.removeAttribute('data-mh-glass-out');
      watch.disconnect();
      el.removeEventListener('animationend', finishOwn);
      el.removeEventListener('animationcancel', finishOwn);
    };
  };
}

/**
 * On a submenu's content: the library has no glass submenu, so the panel is a glass card in the
 * material of the menu it opens from (the library's SURFACE_CARD), still under the pointer.
 */
export function glassSubMenu(menu: GlassMenu | null): Attachment<HTMLElement> {
  return (el) => (menu?.on ? glass({ ...SURFACE_CARD, swell: false, pull: false })(el) : undefined);
}
