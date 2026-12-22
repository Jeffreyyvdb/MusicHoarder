import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';

/**
 * The now-playing equalizer animates for as long as a song plays with its row on screen, so the
 * property it animates decides what every one of those frames costs. A transform runs on the
 * compositor. `height`, which it used to animate, had the browser lay the document out and paint
 * it sixty times a second, for three bars.
 *
 * No test in this suite renders a component, so this reads the shared rule in `src/app.css` and
 * verifies that none of the track components carry a local copy of it.
 */
const TRACK_COMPONENTS = [
  'PlaybackEqualizer.svelte',
  'file-browser/TrackList.svelte',
  'file-browser/AlbumPage.svelte',
  'v2/LibraryArtistDetailV2.svelte',
  'catalog/CatalogTrackRows.svelte'
];

/** Properties a browser animates without layout or paint. */
const COMPOSITED = ['transform', 'opacity'];

function equalizerCssFromApp(): string {
  const appCss = readFileSync(new URL('../../app.css', import.meta.url), 'utf8');
  const start = appCss.indexOf('.mh-eq {');
  expect(start, '.mh-eq { is missing from app.css').toBeGreaterThanOrEqual(0);
  return appCss.slice(start);
}

/** The body of the first block that `opener` starts, braces matched. */
function blockAfter(css: string, opener: string): string {
  const start = css.indexOf('{', css.indexOf(opener));
  expect(css.indexOf(opener), `${opener} is missing`).toBeGreaterThanOrEqual(0);
  let depth = 0;
  for (let i = start; i < css.length; i++) {
    if (css[i] === '{') depth += 1;
    else if (css[i] === '}' && --depth === 0) return css.slice(start + 1, i);
  }
  throw new Error(`${opener} never closes`);
}

function propertiesIn(block: string): string[] {
  return [...block.matchAll(/([a-z-]+)\s*:/g)].map((match) => match[1]);
}

describe('the shared now-playing equalizer in app.css', () => {
  const css = equalizerCssFromApp();

  it('animates only what the compositor can animate by itself', () => {
    const keyframes = blockAfter(css, '@keyframes mh-eq');
    const animated = propertiesIn(keyframes);
    expect(animated.length).toBeGreaterThan(0);
    expect(animated.filter((property) => !COMPOSITED.includes(property))).toEqual([]);
    expect(keyframes).toMatch(/scaleY\(/);
  });

  it('scales the bars from their foot for at most 5s and settles into a staggered playing pose', () => {
    const playing = blockAfter(css, '.mh-eq.is-playing >');
    expect(playing).toMatch(/animation:\s*mh-eq\b/);
    expect(playing).not.toContain('infinite');
    expect(playing).toMatch(/transform-origin:\s*bottom/);

    const match = playing.match(/animation:\s*mh-eq\s+([\d.]+)s\s+ease-in-out\s+(\d+)/);
    expect(
      match,
      '.mh-eq.is-playing > i should have a finite duration and iteration count'
    ).not.toBeNull();
    const totalSeconds = Number(match![1]) * Number(match![2]);
    expect(totalSeconds).toBeGreaterThan(0);
    expect(totalSeconds).toBeLessThanOrEqual(5);

    const barScales = [1, 2, 3].map((n) => {
      const barBlock = blockAfter(css, `.mh-eq.is-playing > i:nth-child(${n})`);
      const scaleMatch = barBlock.match(/transform:\s*scaleY\(([\d.]+)\)/);
      expect(scaleMatch, `bar ${n} should define a static scaleY playing pose`).not.toBeNull();
      return Number(scaleMatch![1]);
    });
    expect(new Set(barScales).size).toBeGreaterThan(1);
  });

  it('holds still under Reduce Motion in the staggered playing pose', () => {
    const reduced = blockAfter(css, '@media (prefers-reduced-motion: reduce)');
    const bars = blockAfter(reduced, '.mh-eq.is-playing >');
    expect(bars).toMatch(/animation:\s*none/);
  });

  it.each(TRACK_COMPONENTS)('does not duplicate @keyframes mh-eq in %s', (file) => {
    const source = readFileSync(new URL(`./${file}`, import.meta.url), 'utf8');
    expect(source).not.toContain('@keyframes mh-eq');
  });
});
