import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { artworkSwipe } from './artwork-swipe.ts';
import { dragDismiss } from './drag-dismiss.ts';

class Rail extends EventTarget {
  style = { transform: '', touchAction: '' };
  getBoundingClientRect() {
    return { width: 400 };
  }
}

let rail: Rail;
let time: number;

beforeEach(() => {
  rail = new Rail();
  time = 0;
  vi.useFakeTimers();
  vi.stubGlobal('requestAnimationFrame', (fn: FrameRequestCallback) =>
    setTimeout(() => fn(performance.now()), 16)
  );
  vi.stubGlobal('cancelAnimationFrame', clearTimeout);
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function touch(type: string, dx = 0, dy = 0, ms = 16, fingers = 1) {
  const finger = { identifier: 1, clientX: 200 + dx, clientY: 300 + dy };
  const event = new Event(type, { cancelable: true });
  time += ms;
  Object.defineProperty(event, 'timeStamp', { value: time });
  rail.dispatchEvent(
    Object.assign(event, {
      changedTouches: [finger],
      touches:
        type === 'touchend'
          ? []
          : Array.from({ length: fingers }, (_, i) => ({ ...finger, identifier: i + 1 }))
    })
  );
  return event;
}

function attach() {
  const options = {
    songId: 1,
    loadingSongId: null,
    onstart: vi.fn(),
    hasPreview: vi.fn(() => true),
    onstep: vi.fn(() => true),
    onrest: vi.fn()
  };
  const action = artworkSwipe(rail as unknown as HTMLElement, options);
  return { action, options };
}

describe('Now Playing artwork', () => {
  it('moves one-to-one, can reverse direction and only steps once on lift', () => {
    const { options } = attach();
    touch('touchstart');
    expect(touch('touchmove', -135, 20).defaultPrevented).toBe(true);
    expect(rail.style.transform).toBe('translate3d(-135px, 0, 0)');
    touch('touchmove', 120, 10);
    expect(rail.style.transform).toBe('translate3d(120px, 0, 0)');
    expect(options.onstep).not.toHaveBeenCalled();
    touch('touchend', 120);
    expect(options.onstep).toHaveBeenCalledExactlyOnceWith('previous');
    vi.advanceTimersByTime(500);
    expect(options.onrest).toHaveBeenCalledOnce();
    expect(rail.style.transform).toBe('');
  });

  it('accepts a short flick left but ignores a twitch, a slow drag and a finger held still', () => {
    const { options } = attach();
    for (const [dx, ms, rest] of [
      [-24, 10, 10],
      [-52, 200, 10],
      [-40, 16, 150]
    ]) {
      touch('touchstart');
      touch('touchmove', dx, 0, ms);
      touch('touchend', dx, 0, rest);
      vi.advanceTimersByTime(500);
      expect(rail.style.transform).toBe('');
    }
    expect(options.onstep).not.toHaveBeenCalled();
    touch('touchstart');
    touch('touchmove', -40);
    touch('touchend', -40);
    expect(options.onstep).toHaveBeenCalledExactlyOnceWith('next');
  });

  it('lets the sheet own a downward start even if the finger then turns sideways', () => {
    const { options } = attach();
    const onend = vi.fn();
    dragDismiss(rail as unknown as HTMLElement, {
      onstart: vi.fn(),
      onmove: vi.fn(),
      onend,
      oncancel: vi.fn()
    });
    touch('touchstart');
    touch('touchmove', -2, 7);
    touch('touchmove', -160, 40);
    touch('touchend', -160, 40);
    expect(onend).toHaveBeenCalledOnce();
    expect(options.onstart).not.toHaveBeenCalled();
    expect(options.onstep).not.toHaveBeenCalled();
  });

  it('cancels a long drag when the finger flicks back toward the current cover', () => {
    const { options } = attach();
    touch('touchstart');
    touch('touchmove', -300);
    touch('touchmove', -110);
    touch('touchend', -110);
    vi.advanceTimersByTime(500);
    expect(options.onstep).not.toHaveBeenCalled();
    expect(rail.style.transform).toBe('');
  });

  it('springs back on cancellation, a second finger, or a track change mid-drag', () => {
    const { options, action } = attach();
    for (const cancel of [
      () => touch('touchcancel', -180),
      () => touch('touchstart', 50, 0, 16, 2),
      () => action.update({ ...options, songId: 2 })
    ]) {
      touch('touchstart');
      touch('touchmove', -180);
      cancel();
      touch('touchend', -180);
      vi.advanceTimersByTime(500);
      expect(rail.style.transform).toBe('');
    }
    expect(options.onstep).not.toHaveBeenCalled();
    expect(options.onrest).toHaveBeenCalledTimes(3);
  });

  it('leaves browsed songs alone and resists a drag without a neighbouring cover', () => {
    const { options, action } = attach();
    action.update({ ...options, songId: null });
    touch('touchstart');
    expect(touch('touchmove', -130).defaultPrevented).toBe(false);
    touch('touchend', -130);
    expect(options.onstep).not.toHaveBeenCalled();

    options.hasPreview.mockReturnValue(false);
    options.onstep.mockReturnValue(false);
    action.update(options);
    touch('touchstart');
    touch('touchmove', -130);
    expect(rail.style.transform).toBe('translate3d(-26px, 0, 0)');
    touch('touchend', -130);
    vi.advanceTimersByTime(500);
    expect(rail.style.transform).toBe('');
  });

  it('keeps the incoming cover centred through a slow stream check, then releases it', () => {
    const { options, action } = attach();
    touch('touchstart');
    touch('touchmove', -160, 0, 300);
    touch('touchend', -160);
    action.update({ ...options, loadingSongId: 2 });
    vi.advanceTimersByTime(500);
    expect(rail.style.transform).toBe('translate3d(-400px, 0, 0)');
    expect(options.onrest).not.toHaveBeenCalled();
    touch('touchstart');
    touch('touchmove', -180);
    touch('touchend', -180);
    expect(options.onstep).toHaveBeenCalledOnce();
    action.update({ ...options, songId: 2 });
    expect(rail.style.transform).toBe('');
    expect(options.onrest).toHaveBeenCalledOnce();
  });

  it.each([64, 500])(
    'springs back from the visible offset if loading fails after %i ms',
    (delay) => {
      const { action, options } = attach();
      touch('touchstart');
      touch('touchmove', -160);
      touch('touchend', -160);
      action.update({ ...options, loadingSongId: 2 });
      vi.advanceTimersByTime(delay);
      const before = rail.style.transform;
      action.update(options);
      expect(rail.style.transform).toBe(before);
      vi.advanceTimersByTime(64);
      expect(rail.style.transform).not.toBe('');
      expect(rail.style.transform).not.toBe(before);
      vi.advanceTimersByTime(400);
      expect(rail.style.transform).toBe('');
      expect(options.onrest).toHaveBeenCalledOnce();
    }
  );

  it('can catch a fast slide without overshooting or letting the old animation reset a new drag', () => {
    const { action, options } = attach();
    touch('touchstart');
    touch('touchmove', -350);
    touch('touchend', -350);
    action.update({ ...options, songId: 2 });
    vi.advanceTimersByTime(48);
    const x = () => Number(rail.style.transform.match(/\((-?[\d.]+)px/)?.[1]);
    const incoming = x() + 400;
    expect(incoming).toBeGreaterThan(0);
    expect(incoming).toBeLessThan(50);
    touch('touchstart');
    touch('touchmove', 60);
    vi.advanceTimersByTime(500);
    expect(x()).toBeCloseTo(incoming + 60);
    expect(options.onrest).not.toHaveBeenCalled();
    action.destroy();
  });

  it('settles immediately under reduced motion', () => {
    vi.stubGlobal('window', { matchMedia: () => ({ matches: true }) });
    const { options } = attach();
    touch('touchstart');
    touch('touchmove', -120);
    touch('touchend', -120);
    expect(options.onstep).toHaveBeenCalledExactlyOnceWith('next');
    expect(options.onrest).toHaveBeenCalledOnce();
    expect(rail.style.transform).toBe('');
  });
});
