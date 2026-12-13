import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  CLICK_SWALLOW_MS,
  SLOP,
  contentChildren,
  createHorizontalSwipe,
  findTouch,
  resistedTravel,
  vibrateTick,
  type HorizontalSwipeConfig,
  type SwipeSign
} from './horizontal-swipe.ts';

class FakeElement extends EventTarget {
  style: Record<string, string> = {};
  children: unknown[] = [];
}

let node: FakeElement;
let clock = 0;

beforeEach(() => {
  vi.useFakeTimers();
  vi.stubGlobal('HTMLElement', FakeElement);
  vi.stubGlobal('navigator', { vibrate: vi.fn() });
  node = new FakeElement();
  clock = 0;
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function touch(
  type: string,
  x: number,
  y: number,
  { ms = 16, fingers = 1, id = 3, cancelable = true } = {}
): Event {
  clock += ms;
  const t = { identifier: id, clientX: x, clientY: y };
  const e = new Event(type, { cancelable });
  const lifted = type === 'touchend' || type === 'touchcancel';
  Object.defineProperty(e, 'timeStamp', { value: clock });
  return Object.assign(e, {
    touches: lifted ? [] : Array.from({ length: fingers }, () => t),
    changedTouches: [t]
  });
}

function attach(overrides: Partial<HorizontalSwipeConfig> = {}) {
  const onMove = vi.fn();
  const onEnd = vi.fn();
  const onCancel = vi.fn();
  const onDecide = vi.fn();
  const onArmedChange = vi.fn();
  const controller = createHorizontalSwipe(node as unknown as HTMLElement, {
    sign: () => 1,
    commitDistance: () => 64,
    onMove,
    onEnd,
    onCancel,
    onDecide,
    onArmedChange,
    ...overrides
  });
  return { controller, onMove, onEnd, onCancel, onDecide, onArmedChange };
}

describe('resistedTravel', () => {
  it('clamps negative travel to 0 and follows 1:1 up to commit', () => {
    expect(resistedTravel(-20, 64, 0.3)).toBe(0);
    expect(resistedTravel(0, 64, 0.3)).toBe(0);
    expect(resistedTravel(40, 64, 0.3)).toBe(40);
    expect(resistedTravel(64, 64, 0.3)).toBe(64);
  });

  it('applies linear resistance past commit', () => {
    expect(resistedTravel(164, 64, 0.3)).toBeCloseTo(94);
    expect(resistedTravel(180, 80, 0.35)).toBeCloseTo(115);
  });
});

describe('vibrateTick', () => {
  it('invokes navigator.vibrate with 10ms by default', () => {
    const vibrate = vi.fn();
    vi.stubGlobal('navigator', { vibrate });
    vibrateTick();
    expect(vibrate).toHaveBeenCalledWith(10);
  });

  it('swallows errors thrown by navigator.vibrate', () => {
    vi.stubGlobal('navigator', {
      vibrate: vi.fn(() => {
        throw new Error('no user activation');
      })
    });
    expect(() => vibrateTick()).not.toThrow();
  });

  it('is a no-op when navigator.vibrate is unavailable', () => {
    vi.stubGlobal('navigator', {});
    expect(() => vibrateTick()).not.toThrow();
  });
});

describe('findTouch', () => {
  it('returns the touch matching the identifier, or null when absent', () => {
    const first = { identifier: 1, clientX: 10, clientY: 20 } as Touch;
    const second = { identifier: 7, clientX: 30, clientY: 40 } as Touch;
    const list = [first, second] as unknown as TouchList;
    expect(findTouch(list, 7)).toBe(second);
    expect(findTouch(list, 99)).toBeNull();
  });
});

describe('contentChildren', () => {
  it('filters out the excluded element and non-HTMLElement children', () => {
    const rail = new FakeElement();
    const content = new FakeElement();
    const svgLike = { tagName: 'svg' };
    node.children = [rail, content, svgLike];
    expect(contentChildren(node as unknown as HTMLElement, rail as unknown as HTMLElement)).toEqual(
      [content]
    );
  });
});

describe('createHorizontalSwipe', () => {
  it('keeps row and reply swipes after scroll drift but lets artwork yield to scrolling', () => {
    for (const requireCancelable of [undefined, true]) {
      const { controller, onEnd } = attach({ requireCancelable });
      node.dispatchEvent(touch('touchstart', 100, 200));
      node.dispatchEvent(touch('touchmove', 106, 204));
      node.dispatchEvent(touch('touchmove', 111, 207, { cancelable: false }));
      node.dispatchEvent(touch('touchmove', 220, 216, { cancelable: false }));
      node.dispatchEvent(touch('touchend', 220, 216));
      if (requireCancelable) expect(onEnd).not.toHaveBeenCalled();
      else expect(onEnd).toHaveBeenCalledWith(expect.objectContaining({ armed: true }));
      controller.destroy();
    }
  });

  it('locks scroll before SLOP only when movement is clearly sideways', () => {
    const { onDecide } = attach();
    node.dispatchEvent(touch('touchstart', 100, 200, { ms: 0 }));

    // Small vertical-biased jitter inside SLOP: must not preventDefault.
    const jitter = touch('touchmove', 102, 203);
    node.dispatchEvent(jitter);
    expect(jitter.defaultPrevented).toBe(false);
    expect(onDecide).not.toHaveBeenCalled();

    // Clearly sideways (dx >= 4 and |dx| >= 2 * |dy|) while still below SLOP: prevents scroll.
    const sideways = touch('touchmove', 106, 202);
    expect(Math.hypot(6, 2)).toBeLessThan(SLOP);
    node.dispatchEvent(sideways);
    expect(sideways.defaultPrevented).toBe(true);
    expect(onDecide).not.toHaveBeenCalled();
  });

  it('excludes touches in the left-edge strip for right swipes only', () => {
    let direction: SwipeSign = 1;
    const { onDecide } = attach({ sign: () => direction });

    // Right swipe from x <= 20 is ignored.
    node.dispatchEvent(touch('touchstart', 15, 200, { ms: 0 }));
    node.dispatchEvent(touch('touchmove', 60, 200));
    node.dispatchEvent(touch('touchend', 60, 200));
    expect(onDecide).not.toHaveBeenCalled();

    // Left swipe from x <= 20 is not blocked by the left-edge guard.
    direction = -1;
    node.dispatchEvent(touch('touchstart', 15, 200, { ms: 0 }));
    node.dispatchEvent(touch('touchmove', 0, 200));
    node.dispatchEvent(touch('touchend', 0, 200));
    expect(onDecide).toHaveBeenCalledOnce();
  });

  it('blocks new touches while busy and cancels on a second finger', () => {
    let busy = true;
    const { onDecide, onCancel } = attach({ isBusy: () => busy });

    node.dispatchEvent(touch('touchstart', 100, 200, { ms: 0 }));
    node.dispatchEvent(touch('touchmove', 140, 200));
    expect(onDecide).not.toHaveBeenCalled();

    busy = false;
    node.dispatchEvent(touch('touchstart', 100, 200, { ms: 0 }));
    node.dispatchEvent(touch('touchmove', 140, 200));
    expect(onDecide).toHaveBeenCalledOnce();

    node.dispatchEvent(touch('touchstart', 180, 200, { fingers: 2, id: 4 }));
    expect(onCancel).toHaveBeenCalledOnce();
  });

  it('swallows the trailing click and expires after CLICK_SWALLOW_MS', () => {
    attach();
    const onClick = vi.fn();
    node.addEventListener('click', onClick);

    // First swipe: immediate click is swallowed.
    node.dispatchEvent(touch('touchstart', 100, 200, { ms: 0 }));
    node.dispatchEvent(touch('touchmove', 140, 200));
    node.dispatchEvent(touch('touchend', 140, 200));
    const immediate = new Event('click', { cancelable: true });
    node.dispatchEvent(immediate);
    expect(immediate.defaultPrevented).toBe(true);
    expect(onClick).not.toHaveBeenCalled();

    // Second swipe: after CLICK_SWALLOW_MS, a later tap goes through untouched.
    node.dispatchEvent(touch('touchstart', 100, 200, { ms: 0 }));
    node.dispatchEvent(touch('touchmove', 140, 200));
    node.dispatchEvent(touch('touchend', 140, 200));
    vi.advanceTimersByTime(CLICK_SWALLOW_MS);
    const later = new Event('click', { cancelable: true });
    node.dispatchEvent(later);
    expect(later.defaultPrevented).toBe(false);
    expect(onClick).toHaveBeenCalledOnce();
  });

  it('restores original touchAction on disable toggle and destroy', () => {
    node.style.touchAction = 'manipulation';
    let disabled = false;
    const { controller } = attach({ isDisabled: () => disabled });

    expect(node.style.touchAction).toBe('pan-y pinch-zoom');

    disabled = true;
    controller.update();
    expect(node.style.touchAction).toBe('manipulation');

    disabled = false;
    controller.update();
    expect(node.style.touchAction).toBe('pan-y pinch-zoom');

    controller.destroy();
    expect(node.style.touchAction).toBe('manipulation');
  });
});
