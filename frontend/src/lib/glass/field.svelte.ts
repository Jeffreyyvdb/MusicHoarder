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
 * The library drops the host's border and box-shadow once it has drawn (`[data-glass-ready]`), and
 * with them a Tailwind focus ring, which is a box-shadow. FIELD_CSS therefore draws the ring on a
 * pseudo-element, from the same `--ring` and `--destructive` the plain field uses.
 */
import { glass, injectGlassCss } from 'liquid-glass-svelte';
import type { Attachment } from 'svelte/attachments';
import { glassActive } from './glass-mode.svelte.ts';
import type { GlassSurfaceOptions } from './glass.ts';

/**
 * Search's field glass in the library (GlassSearch.svelte's OPTICS, which GlassInput repeats): a
 * frosted face that takes a quarter of the kit's light, a hairline of dark on the edge, vivid colour
 * through it and a soft shadow, so a field and a search field side by side are one material.
 */
const FIELD_OPTICS = {
  outlineColor: '#000000',
  outlineAlpha: 0.13,
  outlineWidth: 0.85,
  inner: 0.25,
  reflection: 0.25,
  caustic: 0.25,
  rim: 0.75,
  mirror: 0.25,
  saturation: 2,
  shadow: 1.74,
  shadowSoftness: 4.17,
  shadowOffset: 1.82,
  shadowFlush: true
} satisfies NonNullable<GlassSurfaceOptions['optics']>;

/** A field is a surface a press lights where it lands, never pulled or swollen: it holds the caret. */
export const fieldGlass = {
  material: 'clear',
  swell: false,
  pull: false,
  tint: 0.74,
  blur: 3.5,
  optics: FIELD_OPTICS
} satisfies GlassSurfaceOptions;

/** How far outside the viewport a field already holds its glass, so it is drawn before it scrolls in. */
const NEAR = '120px';

const FIELD_CSS = `

[data-slot=glass-field][data-glass-ready]>:is(input,textarea){background:transparent!important;border-color:transparent!important;box-shadow:none!important}
[data-slot=glass-field]:has(>:is(input,textarea):disabled){opacity:.5}
[data-slot=glass-field]:has(>:is(input,textarea):disabled)>:is(input,textarea){opacity:1!important}
[data-mh-glass-field][data-glass-ready]::after{content:'';position:absolute;inset:0;z-index:1;border-radius:inherit;pointer-events:none;transition:box-shadow .15s}
[data-mh-glass-field][data-glass-ready]:has(:is(input,textarea):focus-visible)::after{box-shadow:0 0 0 1.5px var(--ring),0 0 0 4px color-mix(in oklab,var(--ring) 40%,transparent)}
[data-mh-glass-field][data-glass-ready]:has([aria-invalid=true])::after{box-shadow:0 0 0 1.5px var(--destructive),0 0 0 4px color-mix(in oklab,var(--destructive) 35%,transparent)}
[data-mh-glass-field][data-glass-ready][data-glass-tone=dark]{color:#fff}
[data-mh-glass-field][data-glass-ready][data-glass-tone=light]{color:#171717}
[data-mh-glass-field][data-glass-ready] :is(input,textarea)::placeholder{color:color-mix(in srgb,currentColor 60%,transparent)}
[data-mh-glass-field][data-glass-ready] :is(svg,[data-slot=input-group-addon],[data-slot=input-group-text]){color:color-mix(in srgb,currentColor 65%,transparent)}
@media (prefers-reduced-motion:reduce){[data-mh-glass-field][data-glass-ready]::after{transition:none}}
`;

/**
 * On the element that is the field's body, while the theme is on: glass while the field is near the
 * viewport, nothing (its own look) while it is far. Switching the theme adds or removes it live.
 */
export function glassField(options: GlassSurfaceOptions = fieldGlass): Attachment<HTMLElement> {
  return (host) => {
    if (!glassActive()) return;
    injectGlassCss('mh-glass-field', FIELD_CSS);
    host.setAttribute('data-mh-glass-field', '');
    let release: (() => void) | undefined;
    let stop: (() => void) | undefined;
    const hold = () => {
      if (stop) return;
      stop = $effect.root(() => {
        release = glass(options)(host) as (() => void) | undefined;
      });
    };
    const drop = () => {
      release?.();
      stop?.();
      release = stop = undefined;
    };
    const watch = new IntersectionObserver(([entry]) => (entry.isIntersecting ? hold() : drop()), {
      rootMargin: NEAR
    });
    watch.observe(host);
    return () => {
      watch.disconnect();
      drop();
      host.removeAttribute('data-mh-glass-field');
    };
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
