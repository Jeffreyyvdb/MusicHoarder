/**
 * Text fields under the Glass theme: an input group, a search field, or the wrapper GlassField.svelte
 * puts round a bare Input or Textarea. Each is a clear glass body, drawn as liquid-glass-svelte's own
 * GlassInput and GlassSearch draw theirs (frosted, one material side by side), and keeps what a field
 * needs: the caret, the clear button and addons on top, and a focus ring and an invalid state that
 * show over any backdrop. Nothing here runs while the theme is off.
 *
 * Glass costs a canvas and a few observers per host, and a settings page has dozens of fields, so a
 * field holds glass only while it is within a screenful of the viewport. Outside that it is the
 * plain MusicHoarder field, which is what it is before its first glass frame anyway.
 *
 * The library's `glassField` draws it (GlassInput's optics and its focus and invalid rings, from the
 * same `--ring` and `--destructive` the plain field uses).
 */
import type { Attachment } from 'svelte/attachments';
import { glassActive } from './glass-mode.svelte.ts';
import { withEngine } from './glass.svelte.ts';

/**
 * A disabled bare control fades as the plain field does: on the wrapper, which holds the glass. And
 * the library rings the glass body on focus, so the plain field's own outline would be a second ring
 * round (or, in a group, across) it: it goes clear rather than away, so forced colours still show it. A focused field that is also invalid keeps its red inside
 * the focus ring, as the plain one does.
 */
const FIELD_CSS = `
:is([data-glass-field][data-glass-ready],[data-glass-field][data-glass-ready]>:is(input,textarea)){outline-color:transparent!important}
[data-glass-field][data-glass-ready]:has([aria-invalid=true]):has(:is(input,textarea):focus-visible)::after{box-shadow:0 0 0 1.5px var(--destructive),0 0 0 3.5px var(--ring)}
[data-slot=glass-field]:has(>:is(input,textarea):disabled){opacity:.5}
[data-slot=glass-field]:has(>:is(input,textarea):disabled)>:is(input,textarea){opacity:1!important}
`;

/**
 * The library's field casts the wide, deep shadow of its cards, made for a lone field on a hero. On
 * a page's own white, with rows and buttons right under a field, that is a grey smear over them.
 */
const SHADOW = { shadow: 0.55, shadowSoftness: 0.8, shadowOffset: 0.35 };

/**
 * On the element that is the field's body, while the theme is on: glass while the field is near the
 * viewport, nothing (its own look) while it is far. Switching the theme adds or removes it live.
 */
export function glassField(): Attachment<HTMLElement> {
  return (host) => {
    if (!glassActive()) return;
    return withEngine(({ glassField: field, GLASS_FIELD, injectGlassCss }) => {
      injectGlassCss('mh-glass-field', FIELD_CSS);
      return field({
        options: { ...GLASS_FIELD, optics: { ...GLASS_FIELD.optics, ...SHADOW } }
      })(host);
    });
  };
}

/**
 * Classes that place a field (its width, its margins, its share of a flex row) go to the wrapper
 * GlassField puts round a bare Input, because the wrapper is what takes the room; the rest (height,
 * radius, type, colour) stay on the control. A variant prefix (`md:flex-1`) travels with its class.
 */
const PLACEMENT =
  /^(?:[\w-]+:)*(?:-?(?:w|min-w|max-w|m[trblxyse]?|flex|basis|self|justify-self|col|row|order|grow|shrink)-\S+|grow|shrink)$/;

export function splitFieldClass(className: string | null | undefined): {
  host: string;
  control: string;
} {
  const host: string[] = [];
  const control: string[] = [];
  for (const token of (className ?? '').split(/\s+/).filter(Boolean)) {
    (PLACEMENT.test(token) ? host : control).push(token);
  }
  return { host: host.join(' '), control: control.join(' ') };
}
