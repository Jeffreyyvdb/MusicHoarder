import * as fc from 'fast-check';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { swipeRow } from './swipe-row.ts';

class FakeElement extends EventTarget {
  style: Record<string, string> = {};
  dataset: Record<string, string> = {};
  children: FakeElement[] = [];
  innerHTML = '';
  setAttribute() {}
  append(child: FakeElement) {
    this.children.push(child);
  }
  prepend(child: FakeElement) {
    this.children.unshift(child);
  }
  getBoundingClientRect() {
    return { width: 400 };
  }
}

beforeEach(() => {
  vi.stubGlobal('HTMLElement', FakeElement);
  vi.stubGlobal('window', { matchMedia: () => ({ matches: false }) });
  vi.stubGlobal('getComputedStyle', () => ({ position: 'relative' }));
  vi.stubGlobal('navigator', { vibrate: vi.fn() });
  vi.stubGlobal('document', { createElement: () => new FakeElement() });
});

const X0 = 200;
const Y0 = 300;

/** Attaches to a fresh row and returns a `move(dx, dy)` that reports whether it was prevented. */
function startTouch(side: 'leading' | 'trailing') {
  const row = new FakeElement();
  row.append(new FakeElement());
  swipeRow(row as unknown as HTMLElement, {
    side,
    tone: 'primary',
    icon: '<svg></svg>',
    onswipe: vi.fn()
  });
  const event = (type: string, x: number, y: number) => {
    const t = { identifier: 3, clientX: x, clientY: y };
    return Object.assign(new Event(type, { cancelable: true }), {
      touches: [t],
      changedTouches: [t]
    });
  };
  row.dispatchEvent(event('touchstart', X0, Y0));
  return (dx: number, dy: number) => {
    const e = event('touchmove', X0 + dx, Y0 + dy);
    row.dispatchEvent(e);
    return e.defaultPrevented;
  };
}

const side = fc.constantFrom('leading' as const, 'trailing' as const);
const signOf = (s: 'leading' | 'trailing') => (s === 'leading' ? 1 : -1);

describe('swipe-to-queue (#681)', () => {
  it('once a swipe has gone sideways the swipe way, no later move can scroll the list, however far it drifts', async () => {
    const opening = fc
      .integer({ min: 11, max: 40 })
      .chain((along) => fc.tuple(fc.constant(along), fc.integer({ min: 0, max: along - 1 })));
    const drift = fc.record({
      along: fc.integer({ min: -60, max: 300 }),
      down: fc.integer({ min: -40, max: 400 })
    });
    await fc.assert(
      fc.property(side, opening, fc.array(drift, { maxLength: 12 }), (s, [along, down], rest) => {
        const move = startTouch(s);
        expect(move(along * signOf(s), down)).toBe(true);
        for (const m of rest) expect(move(m.along * signOf(s), m.down)).toBe(true);
      })
    );
  });

  it('a drag that starts with a small jitter and goes on vertically is never held', async () => {
    // Inside the slop and not unmistakably sideways (4px the swipe way and twice the vertical).
    const jitter = fc
      .record({ along: fc.integer({ min: -9, max: 9 }), down: fc.integer({ min: -9, max: 9 }) })
      .filter(
        ({ along, down }) =>
          Math.hypot(along, down) < 10 && !(along >= 4 && Math.abs(along) >= 2 * Math.abs(down))
      );
    const vertical = fc.integer({ min: 11, max: 400 }).chain((dy) =>
      fc.record({
        along: fc.integer({ min: -(dy - 1), max: dy - 1 }),
        down: fc.constantFrom(dy, -dy)
      })
    );
    await fc.assert(
      fc.property(
        side,
        fc.array(jitter, { minLength: 1, maxLength: 3 }),
        fc.array(vertical, { minLength: 1, maxLength: 8 }),
        (s, start, rest) => {
          const move = startTouch(s);
          for (const m of [...start, ...rest])
            expect(move(m.along * signOf(s), m.down)).toBe(false);
        }
      )
    );
  });
});
