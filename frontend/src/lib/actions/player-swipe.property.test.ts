import * as fc from 'fast-check';
import { describe, expect, it, vi } from 'vitest';
import { playerSwipe } from './player-swipe.ts';

class Bar extends EventTarget {
  captured = false;
  hasPointerCapture() {
    return this.captured;
  }
  setPointerCapture() {
    this.captured = true;
  }
  releasePointerCapture() {
    this.captured = false;
  }
}

const X0 = 200;
const Y0 = 300;

/** The first move out of the slop, horizontal-dominant: it starts the drag. */
const opening = fc.integer({ min: 11, max: 120 }).chain((size) =>
  fc.record({
    dx: fc.constantFrom(size, -size),
    dy: fc.integer({ min: -(size - 1), max: size - 1 })
  })
);

/** Anywhere after that: back through the start, inside the slop, or mostly vertical. */
const later = fc.record({
  dx: fc.integer({ min: -150, max: 150 }),
  dy: fc.integer({ min: -150, max: 150 })
});

describe('compact player swipes (#671)', () => {
  it('once a sideways drag has started, every move reports its distance, wherever the finger goes', async () => {
    await fc.assert(
      fc.property(opening, fc.array(later, { maxLength: 20 }), (first, rest) => {
        const node = new Bar();
        const ondrag = vi.fn();
        playerSwipe(node as unknown as HTMLElement, {
          onnext: vi.fn(),
          onprevious: vi.fn(),
          onopen: vi.fn(),
          ondrag
        });
        const send = (type: string, x: number, y: number) =>
          node.dispatchEvent(
            Object.assign(new Event(type, { cancelable: true }), {
              pointerId: 1,
              pointerType: 'touch',
              isPrimary: true,
              clientX: x,
              clientY: y
            })
          );

        send('pointerdown', X0, Y0);
        for (const { dx, dy } of [first, ...rest]) send('pointermove', X0 + dx, Y0 + dy);

        expect(ondrag.mock.calls.map(([dx]) => dx)).toEqual([first, ...rest].map((m) => m.dx));
      })
    );
  });
});
