/**
 * What the app's frosted surfaces ask `glassSurface` for, by kind, so a bar and a card do not each
 * pick their own numbers. A surface that differs says so by spreading one: `{ ...chromeGlass, swell: false }`.
 * Large things never wobble: `swell: false` also turns off the drag-and-spring-back (`pull`).
 */
import type { GlassSurfaceOptions } from './glass.svelte.ts';

/** A bar, card or panel: large, still under the pointer, frosted enough to read text over any backdrop. */
export const panelGlass = {
  material: 'clear',
  swell: false,
  pull: false,
  tint: 0.5,
  blur: 12
} satisfies GlassSurfaceOptions;

/**
 * Chrome that floats over content: a capsule, a disc, a bar docked to an edge. It answers a hover
 * or a press, but is never pulled along by the pointer, because the same elements take swipes and drags.
 */
export const chromeGlass = {
  material: 'clear',
  pull: false,
  tint: 0.45,
  blur: 8
} satisfies GlassSurfaceOptions;

/**
 * A bar with words on it (the tab bar, the MiniPlayer, the composer, the decision bar). Album art
 * passes under these, and through `chromeGlass` the grey of a subtitle measured 1.6:1 over it in
 * light mode, so light glass is frosted further. Dark glass holds 5.8:1 as it is. The text colours
 * that go with it are `.mh-chrome[data-glass-ready]` in app.css.
 */
export const barGlass = {
  ...chromeGlass,
  swell: false,
  tint: 0.72,
  optics: { dark: { tint: chromeGlass.tint } }
} satisfies GlassSurfaceOptions;
