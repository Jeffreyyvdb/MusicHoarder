import * as fc from 'fast-check';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { installBottomInsetTracker } from './viewport-insets.svelte.ts';

afterEach(() => vi.unstubAllGlobals());

type Geometry = { innerHeight: number; height: number; offsetTop: number };

const geometry: fc.Arbitrary<Geometry> = fc
  .record({
    innerHeight: fc.integer({ min: 300, max: 1400 }),
    chrome: fc.integer({ min: -80, max: 500 }),
    offsetTop: fc.integer({ min: 0, max: 300 })
  })
  .map(({ innerHeight, chrome, offsetTop }) => ({
    innerHeight,
    height: Math.max(100, innerHeight - chrome),
    offsetTop
  }));

type Change = { geometry: Geometry; event: 'vv-resize' | 'vv-scroll' | 'window-resize' };

const change: fc.Arbitrary<Change> = fc.record({
  geometry,
  event: fc.constantFrom('vv-resize', 'vv-scroll', 'window-resize')
});

function browser(start: Geometry, installed: 'tab' | 'standalone' | 'ios') {
  const vv = Object.assign(new EventTarget(), { height: start.height, offsetTop: start.offsetTop });
  const win = Object.assign(new EventTarget(), {
    innerHeight: start.innerHeight,
    visualViewport: vv,
    matchMedia: (query: string) => ({
      matches: installed === 'standalone' && query.includes('display-mode'),
      media: query
    })
  });
  const published: string[] = [];
  vi.stubGlobal('window', win);
  vi.stubGlobal('navigator', installed === 'ios' ? { standalone: true } : {});
  vi.stubGlobal('document', {
    documentElement: {
      style: {
        setProperty: (_name: string, value: string) => published.push(value),
        removeProperty: () => {}
      }
    }
  });
  const apply = ({ geometry: g, event }: Change) => {
    win.innerHeight = g.innerHeight;
    vv.height = g.height;
    vv.offsetTop = g.offsetTop;
    (event === 'window-resize' ? win : vv).dispatchEvent(
      new Event(event === 'vv-scroll' ? 'scroll' : 'resize')
    );
  };
  return { published, apply };
}

const inset = (g: Geometry) => `${Math.max(0, g.innerHeight - g.height - g.offsetTop)}px`;

// What the page gets: app.css reads the variable as `var(--mh-vv-bottom, 0px)`.
const read = (published: string[]) => published.at(-1) ?? '0px';

describe('bottom inset tracker', () => {
  it('in a browser tab, always publishes the space below the visual viewport, never negative (#172)', async () => {
    await fc.assert(
      fc.property(geometry, fc.array(change, { maxLength: 8 }), (start, changes) => {
        const { published, apply } = browser(start, 'tab');
        const cleanup = installBottomInsetTracker();
        expect(read(published)).toBe(inset(start));
        for (const next of changes) {
          apply(next);
          expect(read(published)).toBe(inset(next.geometry));
        }
        cleanup();
      })
    );
  });

  it('in an installed app, publishes nothing whatever the viewport does (#496)', async () => {
    await fc.assert(
      fc.property(
        geometry,
        fc.array(change, { maxLength: 8 }),
        fc.constantFrom('standalone' as const, 'ios' as const),
        (start, changes, installed) => {
          const { published, apply } = browser(start, installed);
          const cleanup = installBottomInsetTracker();
          for (const next of changes) apply(next);
          expect(published).toEqual([]);
          cleanup();
        }
      )
    );
  });
});
