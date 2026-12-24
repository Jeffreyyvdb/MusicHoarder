import * as fc from 'fast-check';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { DISMISS_VELOCITY } from '#lib/motion.ts';
import { navBack } from '#lib/stores/nav-back.svelte.ts';
import { EDGE, edgeSwipeBack } from './edge-swipe-back.ts';

vi.mock('#lib/navigation/back-preview.ts', () => ({
  backPreviews: { get: () => null },
  copyBackPreview: () => ({ element: new FakeElement() }),
  mountBackPreview: (preview: { element: FakeElement }) => preview.element
}));

const WIDTH = 393;
const Y = 300;

class FakeElement extends EventTarget {
  style: Record<string, string> = {};
  clientWidth = WIDTH;
  parentElement: FakeElement | null = null;
  getBoundingClientRect() {
    return { width: WIDTH };
  }
  setAttribute() {}
  remove() {}
}

beforeEach(() => {
  vi.useFakeTimers();
  vi.stubGlobal('window', {
    innerWidth: WIDTH,
    innerHeight: 852,
    matchMedia: (q: string) => ({ matches: q.includes('display-mode') })
  });
  vi.stubGlobal('getComputedStyle', () => ({ backgroundColor: 'white' }));
  vi.stubGlobal('navigator', { vibrate: vi.fn() });
  vi.stubGlobal('document', {
    querySelector: () => null,
    createElement: () => new FakeElement(),
    body: { appendChild: () => {} }
  });
});

/** A fresh page with the gesture on it, and a finger whose events carry their own clock. */
function page() {
  const node = new FakeElement();
  node.parentElement = new FakeElement();
  const back = vi.fn();
  const clear = navBack.set(back);
  const action = edgeSwipeBack(node as unknown as HTMLElement);
  let clock = 0;
  const send = (type: string, x: number, dt: number) => {
    clock += dt;
    const touch = { identifier: 7, clientX: x, clientY: Y };
    const e = Object.assign(new Event(type, { cancelable: true }), {
      touches: type === 'touchend' ? [] : [touch],
      changedTouches: [touch]
    });
    Object.defineProperty(e, 'timeStamp', { value: clock });
    Object.defineProperty(e, 'target', { value: { closest: () => null } });
    node.dispatchEvent(e);
  };
  const done = () => {
    action.destroy();
    clear();
  };
  return { node, back, send, done };
}

const start = fc.integer({ min: 0, max: EDGE });
const step = fc.integer({ min: 8, max: 40 });

describe('edge swipe Back (#663)', () => {
  it('the page follows the finger one-to-one, held between the edge and its own width', async () => {
    await fc.assert(
      fc.property(
        start,
        fc.integer({ min: 11, max: 80 }),
        fc.array(fc.integer({ min: -60, max: WIDTH + 60 }), { maxLength: 15 }),
        (x0, opening, path) => {
          const { node, send, done } = page();
          send('touchstart', x0, 0);
          for (const x of [x0 + opening, ...path]) {
            send('touchmove', x, 16);
            expect(node.style.transform).toBe(
              `translate3d(${Math.min(WIDTH, Math.max(0, x - x0))}px, 0, 0)`
            );
          }
          done();
        }
      )
    );
  });

  it('a release while the finger heads back to the edge never goes back, however far the page was pulled', async () => {
    await fc.assert(
      fc.property(
        start,
        fc.array(fc.integer({ min: 11, max: 120 }), { minLength: 1, maxLength: 10 }),
        step,
        fc.integer({ min: 1, max: 80 }),
        (x0, forward, dt, back) => {
          const { send, back: goBack, done } = page();
          send('touchstart', x0, 0);
          let x = x0;
          for (const d of forward) send('touchmove', (x += d), dt);
          // Back toward the edge, faster than a dismissal's velocity.
          const reverse = Math.max(back, Math.floor(DISMISS_VELOCITY * dt) + 1);
          send('touchmove', x - reverse, dt);
          send('touchend', x - reverse, dt);
          expect(goBack).not.toHaveBeenCalled();
          done();
        }
      )
    );
  });
});
