import * as fc from 'fast-check';
import { describe, expect, it, vi } from 'vitest';
import { verticalWheel } from './vertical-wheel.ts';

class FakeElement extends EventTarget {
  overflowY = 'visible';
  scrollHeight = 100;
  clientHeight = 100;
  scrolledBy: number[] = [];
  parentElement: FakeElement | null = null;
  ownerDocument = { scrollingElement: null as FakeElement | null };
  scrollBy({ top }: { top: number }) {
    this.scrolledBy.push(top);
  }
}

const ancestor = fc.record({
  overflowY: fc.constantFrom('visible', 'hidden', 'clip', 'auto', 'scroll', 'overlay'),
  scrollHeight: fc.integer({ min: 100, max: 4000 }),
  clientHeight: fc.integer({ min: 100, max: 1000 })
});

const wheel = fc.record({
  deltaX: fc.integer({ min: -400, max: 400 }),
  deltaY: fc.integer({ min: -400, max: 400 }),
  deltaMode: fc.constantFrom(0, 1, 2),
  ctrlKey: fc.boolean(),
  shiftKey: fc.boolean(),
  cancelable: fc.boolean()
});

describe('verticalWheel (#729)', () => {
  it('a mostly vertical wheel over a sideways row scrolls the nearest vertical scroller above it by its own distance', async () => {
    vi.stubGlobal('getComputedStyle', (el: FakeElement) => ({ overflowY: el.overflowY }));
    await fc.assert(
      fc.property(fc.array(ancestor, { maxLength: 6 }), wheel, (chain, init) => {
        const documentScroller = new FakeElement();
        const row = new FakeElement();
        row.ownerDocument.scrollingElement = documentScroller;
        const ancestors = chain.map((spec) => Object.assign(new FakeElement(), spec));
        let child = row;
        for (const el of ancestors) {
          child.parentElement = el;
          child = el;
        }
        verticalWheel(row as unknown as HTMLElement);

        const { cancelable, ...fields } = init;
        const e = Object.assign(new Event('wheel', { cancelable }), fields);
        row.dispatchEvent(e);

        const scroller =
          ancestors.find(
            (el) =>
              ['auto', 'scroll', 'overlay'].includes(el.overflowY) &&
              el.scrollHeight > el.clientHeight
          ) ?? documentScroller;
        const ours =
          !init.ctrlKey && !init.shiftKey && Math.abs(init.deltaY) > Math.abs(init.deltaX);
        const pixels =
          init.deltaMode === 1
            ? init.deltaY * 16
            : init.deltaMode === 2
              ? init.deltaY * scroller.clientHeight
              : init.deltaY;

        for (const el of [...ancestors, documentScroller]) {
          expect(el.scrolledBy).toEqual(ours && el === scroller ? [pixels] : []);
        }
        expect(e.defaultPrevented).toBe(ours && cancelable);
      })
    );
  });
});
