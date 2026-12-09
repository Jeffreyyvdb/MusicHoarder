import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { COMMIT, shownTravel, swipeReply } from './swipe-reply';

/**
 * Node has no DOM, so the message is an EventTarget with a style bag and one child (the bubble), and
 * touch events are plain Events carrying `touches`, `changedTouches` and a set `timeStamp`.
 */

class FakeElement extends EventTarget {
  style: Record<string, string> = {};
  children: FakeElement[] = [];
  innerHTML = '';
  setAttribute() {}
  append(child: FakeElement) {
    this.children.push(child);
  }
  prepend(child: FakeElement) {
    this.children.unshift(child);
  }
  querySelector() {
    return null;
  }
  getBoundingClientRect() {
    return { left: 0, top: 0, width: 400, height: 40 };
  }
}

let message: FakeElement;
let body: FakeElement;
let onreply: ReturnType<typeof vi.fn<() => void>>;
let clock = 0;

beforeEach(() => {
  vi.useFakeTimers();
  vi.stubGlobal('HTMLElement', FakeElement);
  vi.stubGlobal('window', { matchMedia: () => ({ matches: false }) });
  vi.stubGlobal('getComputedStyle', () => ({ position: 'relative' }));
  vi.stubGlobal('navigator', { vibrate: vi.fn() });
  vi.stubGlobal('document', { createElement: () => new FakeElement() });
  message = new FakeElement();
  body = new FakeElement();
  message.append(body);
  onreply = vi.fn<() => void>();
  clock = 0;
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function attach(disabled = false) {
  return swipeReply(message as unknown as HTMLElement, { onreply, disabled });
}

/** A touch event `ms` after the previous one. */
function touch(type: string, x: number, y: number, ms = 16, fingers = 1): Event {
  clock += ms;
  const t = { identifier: 3, clientX: x, clientY: y };
  const e = new Event(type, { cancelable: true });
  const lifted = type === 'touchend' || type === 'touchcancel';
  Object.defineProperty(e, 'timeStamp', { value: clock });
  return Object.assign(e, {
    touches: lifted ? [] : Array.from({ length: fingers }, () => t),
    changedTouches: [t]
  });
}

/** Down at (x0, y0), through each x at `ms` apart, then lifted there after `pause` ms. */
function swipe(x0: number, xs: number[], { ms = 16, pause = 16, y = 300 } = {}) {
  message.dispatchEvent(touch('touchstart', x0, y, 0));
  const moves = xs.map((x) => {
    const e = touch('touchmove', x, y, ms);
    message.dispatchEvent(e);
    return e;
  });
  message.dispatchEvent(touch('touchend', xs.at(-1) ?? x0, y, pause));
  return moves;
}

describe('swipeReply', () => {
  it('replies when dragged past the commit distance, then springs back', () => {
    attach();
    const moves = swipe(100, [120, 140, 170, 200], { ms: 60, pause: 200 });
    expect(moves.every((e) => e.defaultPrevented)).toBe(true);
    expect(onreply).toHaveBeenCalledOnce();
    vi.runAllTimers();
    expect(body.style.transform).toBe('');
  });

  it('follows the finger 1:1 to the commit distance and resists past it', () => {
    attach();
    message.dispatchEvent(touch('touchstart', 100, 300, 0));
    message.dispatchEvent(touch('touchmove', 140, 300));
    expect(body.style.transform).toBe('translateX(40px)');
    message.dispatchEvent(touch('touchmove', 100 + COMMIT + 100, 300));
    expect(body.style.transform).toBe(`translateX(${shownTravel(COMMIT + 100)}px)`);
    expect(shownTravel(COMMIT + 100)).toBeLessThan(COMMIT + 100);
  });

  it('springs back without replying from a short, slow drag', () => {
    attach();
    swipe(100, [115, 130, 140], { ms: 80, pause: 200 });
    vi.runAllTimers();
    expect(onreply).not.toHaveBeenCalled();
    expect(body.style.transform).toBe('');
  });

  it('replies to a quick flick short of the commit distance', () => {
    attach();
    swipe(100, [112, 130, 145], { ms: 16, pause: 8 });
    expect(onreply).toHaveBeenCalledOnce();
  });

  it('does not count a flick that stopped before the finger lifted', () => {
    attach();
    swipe(100, [112, 130, 145], { ms: 16, pause: 300 });
    expect(onreply).not.toHaveBeenCalled();
  });

  it('leaves a vertical drag and a leftward one alone', () => {
    attach();
    message.dispatchEvent(touch('touchstart', 100, 300, 0));
    const down = touch('touchmove', 102, 340);
    message.dispatchEvent(down);
    message.dispatchEvent(touch('touchend', 102, 340));
    expect(down.defaultPrevented).toBe(false);

    swipe(200, [180, 150, 100]);
    expect(onreply).not.toHaveBeenCalled();
    expect(body.style.transform ?? '').toBe('');
  });

  it('leaves a touch at the left edge to swipe back', () => {
    attach();
    const moves = swipe(10, [40, 200], { ms: 60 });
    expect(moves.some((e) => e.defaultPrevented)).toBe(false);
    expect(onreply).not.toHaveBeenCalled();
  });

  it('does nothing while disabled', () => {
    attach(true);
    swipe(100, [140, 200, 260], { ms: 60 });
    expect(onreply).not.toHaveBeenCalled();
  });

  it('swallows the click a swipe lift delivers, but not a later tap', () => {
    attach();
    const tapped = vi.fn();
    message.addEventListener('click', tapped);
    swipe(100, [140, 220], { ms: 60 });
    message.dispatchEvent(new Event('click', { cancelable: true }));
    expect(tapped).not.toHaveBeenCalled();
    vi.runAllTimers();
    message.dispatchEvent(new Event('click', { cancelable: true }));
    expect(tapped).toHaveBeenCalledOnce();
  });
});
