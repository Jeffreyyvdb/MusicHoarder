import { describe, expect, it, vi } from 'vitest';
import { indexAfterKey, indexAt, scrub } from './chart-scrub.ts';

function createMockNode(opts: { focusVisible?: boolean; left?: number; width?: number } = {}) {
  const listeners = new Map<string, Set<(event: unknown) => void>>();
  const node = {
    style: { touchAction: 'manipulation' },
    matches: (selector: string) => selector === ':focus-visible' && Boolean(opts.focusVisible),
    getBoundingClientRect: () => ({ left: opts.left ?? 0, width: opts.width ?? 100 }),
    addEventListener(type: string, fn: (event: unknown) => void) {
      let set = listeners.get(type);
      if (!set) {
        set = new Set();
        listeners.set(type, set);
      }
      set.add(fn);
    },
    removeEventListener(type: string, fn: (event: unknown) => void) {
      listeners.get(type)?.delete(fn);
    }
  } as unknown as HTMLElement;

  function dispatch(type: string, event: Record<string, unknown> = {}) {
    for (const fn of listeners.get(type) ?? []) fn(event);
  }

  return { node, dispatch, listeners };
}

describe('indexAt', () => {
  it('divides the width into equal positions and clamps the edges', () => {
    expect(indexAt(100, 100, 300, 3)).toBe(0);
    expect(indexAt(199, 100, 300, 3)).toBe(0);
    expect(indexAt(200, 100, 300, 3)).toBe(1);
    expect(indexAt(399, 100, 300, 3)).toBe(2);
    expect(indexAt(50, 100, 300, 3)).toBe(0);
    expect(indexAt(900, 100, 300, 3)).toBe(2);
  });

  it('has no answer for a box with no width or nothing to select', () => {
    expect(indexAt(10, 0, 0, 3)).toBeNull();
    expect(indexAt(10, 0, 100, 0)).toBeNull();
  });

  it('snaps to the nearest selectable index when the pointer lands on a null gap', () => {
    const values = [10, null, null, null, 20];
    const isSelectable = (i: number) => values[i] !== null;

    expect(indexAt(30, 0, 100, values.length, isSelectable)).toBe(0);
    expect(indexAt(70, 0, 100, values.length, isSelectable)).toBe(4);
    expect(indexAt(5, 0, 100, values.length, isSelectable)).toBe(0);
    expect(indexAt(95, 0, 100, values.length, isSelectable)).toBe(4);
  });

  it('returns null when no index is selectable', () => {
    expect(indexAt(50, 0, 100, 4, () => false)).toBeNull();
  });
});

describe('indexAfterKey', () => {
  it('starts from the newest position when nothing is selected', () => {
    expect(indexAfterKey('ArrowLeft', null, 10)).toBe(9);
    expect(indexAfterKey('ArrowRight', null, 10)).toBe(9);
    expect(indexAfterKey('ArrowDown', null, 10)).toBe(9);
    expect(indexAfterKey('ArrowUp', null, 10)).toBe(9);
  });

  it('steps, clamps, jumps and clears', () => {
    expect(indexAfterKey('ArrowLeft', 3, 10)).toBe(2);
    expect(indexAfterKey('ArrowDown', 3, 10)).toBe(2);
    expect(indexAfterKey('ArrowLeft', 0, 10)).toBe(0);
    expect(indexAfterKey('ArrowRight', 3, 10)).toBe(4);
    expect(indexAfterKey('ArrowUp', 3, 10)).toBe(4);
    expect(indexAfterKey('ArrowRight', 9, 10)).toBe(9);
    expect(indexAfterKey('Home', 5, 10)).toBe(0);
    expect(indexAfterKey('End', 5, 10)).toBe(9);
    expect(indexAfterKey('Escape', 5, 10)).toBeNull();
  });

  it('skips null gaps and clamps to selectable bounds in sparse series', () => {
    const values = [null, 10, null, 20, null];
    const isSelectable = (i: number) => values[i] !== null;

    expect(indexAfterKey('ArrowLeft', null, values.length, isSelectable)).toBe(3);
    expect(indexAfterKey('ArrowRight', null, values.length, isSelectable)).toBe(3);
    expect(indexAfterKey('ArrowLeft', 3, values.length, isSelectable)).toBe(1);
    expect(indexAfterKey('ArrowDown', 3, values.length, isSelectable)).toBe(1);
    expect(indexAfterKey('ArrowLeft', 1, values.length, isSelectable)).toBe(1);
    expect(indexAfterKey('ArrowRight', 1, values.length, isSelectable)).toBe(3);
    expect(indexAfterKey('ArrowUp', 1, values.length, isSelectable)).toBe(3);
    expect(indexAfterKey('ArrowRight', 3, values.length, isSelectable)).toBe(3);
    expect(indexAfterKey('Home', 3, values.length, isSelectable)).toBe(1);
    expect(indexAfterKey('End', 1, values.length, isSelectable)).toBe(3);
    expect(indexAfterKey('Escape', 3, values.length, isSelectable)).toBeNull();
  });

  it('leaves other keys and empty or all-null series to the browser', () => {
    expect(indexAfterKey('Tab', 3, 10)).toBeUndefined();
    expect(indexAfterKey('ArrowLeft', null, 0)).toBeUndefined();
    expect(indexAfterKey('ArrowLeft', null, 3, () => false)).toBeUndefined();
    expect(indexAfterKey('Escape', null, 3, () => false)).toBeUndefined();
  });
});

describe('scrub', () => {
  it('claims horizontal drags for itself and gives the touch action back on destroy', () => {
    const { node, listeners } = createMockNode();

    const action = scrub(node, { count: 3, index: null, onchange: () => {} });
    expect(node.style.touchAction).toBe('pan-y');

    action.destroy();
    expect(node.style.touchAction).toBe('manipulation');
    for (const set of listeners.values()) {
      expect(set.size).toBe(0);
    }
  });

  it('selects the latest selectable index on keyboard focus and steps over null gaps', () => {
    const values = [null, 10, null, 20, null];
    const isSelectable = (i: number) => values[i] !== null;
    const { node, dispatch } = createMockNode({ focusVisible: true });
    let current: number | null = null;
    const onchange = vi.fn((next: number | null) => {
      current = next;
      action.update({ count: values.length, index: current, onchange, isSelectable });
    });

    const action = scrub(node, { count: values.length, index: current, onchange, isSelectable });

    dispatch('focus');
    expect(current).toBe(3);

    const preventDefault = vi.fn();
    dispatch('keydown', { key: 'ArrowLeft', preventDefault });
    expect(preventDefault).toHaveBeenCalledTimes(1);
    expect(current).toBe(1);

    dispatch('keydown', { key: 'Escape', preventDefault });
    expect(current).toBeNull();

    action.destroy();
  });

  it('clears selection on blur only when clearOnBlur is enabled', () => {
    const { node, dispatch } = createMockNode();
    const onchange = vi.fn();

    const action = scrub(node, { count: 4, index: 2, onchange });
    dispatch('blur');
    expect(onchange).not.toHaveBeenCalled();

    action.update({ count: 4, index: 2, onchange, clearOnBlur: true });
    dispatch('blur');
    expect(onchange).toHaveBeenCalledWith(null);

    onchange.mockClear();
    action.update({ count: 4, index: null, onchange, clearOnBlur: true });
    dispatch('blur');
    expect(onchange).not.toHaveBeenCalled();

    action.destroy();
  });

  it('clears selection on mouse pointerleave but keeps touch selection visible', () => {
    const { node, dispatch } = createMockNode();
    const onchange = vi.fn();

    const action = scrub(node, { count: 4, index: 1, onchange });
    dispatch('pointerleave', { pointerType: 'touch' });
    expect(onchange).not.toHaveBeenCalled();

    dispatch('pointerleave', { pointerType: 'mouse' });
    expect(onchange).toHaveBeenCalledWith(null);

    action.destroy();
  });
});
