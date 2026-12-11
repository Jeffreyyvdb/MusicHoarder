import { afterEach, describe, expect, it, vi } from 'vitest';
import { createDragReorder } from '#lib/hooks/drag-reorder.svelte.ts';

type FakeScrollerOptions = {
  top?: number;
  bottom?: number;
  scrollTop?: number;
  maxScrollTop?: number;
};

function createFakeScroller(opts: FakeScrollerOptions = {}) {
  const top = opts.top ?? 0;
  const bottom = opts.bottom ?? 400;
  const maxScrollTop = opts.maxScrollTop ?? 1000;
  let scrollTop = opts.scrollTop ?? 0;

  const scroller = {
    get scrollTop() {
      return scrollTop;
    },
    set scrollTop(value: number) {
      scrollTop = Math.max(0, Math.min(maxScrollTop, value));
    },
    getBoundingClientRect: () => ({
      top,
      bottom,
      left: 0,
      right: 320,
      width: 320,
      height: bottom - top,
      x: 0,
      y: top,
      toJSON: () => ({})
    })
  };

  return scroller as unknown as HTMLElement;
}

type FakeHandleOptions = {
  rowHeight?: number | null;
  captureError?: boolean;
};

function createFakeHandle(opts: FakeHandleOptions = {}) {
  const rowHeight = opts.rowHeight === undefined ? 64 : opts.rowHeight;
  const row = rowHeight === null ? null : { offsetHeight: rowHeight };
  const setPointerCapture = vi.fn((_pointerId: number) => {
    if (opts.captureError) throw new Error('capture failed');
  });

  const handle = {
    closest: vi.fn((selector: string) => (selector === 'li' ? row : null)),
    setPointerCapture
  };

  return {
    handle: handle as unknown as HTMLElement,
    setPointerCapture
  };
}

type FakePointerEventOptions = {
  type?: 'pointerdown' | 'pointermove' | 'pointerup' | 'pointercancel';
  pointerId?: number;
  pointerType?: string;
  button?: number;
  clientY?: number;
  currentTarget?: HTMLElement | null;
};

function createPointerEvent(opts: FakePointerEventOptions = {}) {
  const preventDefault = vi.fn();
  const stopPropagation = vi.fn();

  const event = {
    type: opts.type ?? 'pointerdown',
    pointerId: opts.pointerId ?? 1,
    pointerType: opts.pointerType ?? 'mouse',
    button: opts.button ?? 0,
    clientY: opts.clientY ?? 100,
    currentTarget: opts.currentTarget ?? null,
    preventDefault,
    stopPropagation
  };

  return {
    event: event as unknown as PointerEvent,
    preventDefault,
    stopPropagation
  };
}

function createFakeRaf() {
  let nextId = 1;
  const callbacks = new Map<number, FrameRequestCallback>();
  const requestAnimationFrame = vi.fn((cb: FrameRequestCallback) => {
    const id = nextId++;
    callbacks.set(id, cb);
    return id;
  });
  const cancelAnimationFrame = vi.fn((id: number) => {
    callbacks.delete(id);
  });

  vi.stubGlobal('requestAnimationFrame', requestAnimationFrame);
  vi.stubGlobal('cancelAnimationFrame', cancelAnimationFrame);

  return {
    requestAnimationFrame,
    cancelAnimationFrame,
    pendingCount: () => callbacks.size,
    flushOne() {
      const first = callbacks.entries().next();
      if (first.done) return false;
      const [id, cb] = first.value;
      callbacks.delete(id);
      cb(16);
      return true;
    }
  };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('createDragReorder', () => {
  it('starts idle with no active drag and zero offsets', () => {
    const onCommit = vi.fn();
    const reorder = createDragReorder({ getScroller: () => null, onCommit });

    expect(reorder.isDragging).toBe(false);
    expect(reorder.activePos).toBeNull();
    expect(reorder.target).toBe(-1);
    expect(reorder.offsetFor(0)).toBe(0);
    expect(reorder.offsetFor(2)).toBe(0);
    expect(onCommit).not.toHaveBeenCalled();
  });

  it('guards start against non-primary mouse buttons, missing rows, zero-height rows, capture failures, and concurrent drags', () => {
    const onCommit = vi.fn();
    const scroller = createFakeScroller();
    const reorder = createDragReorder({ getScroller: () => scroller, onCommit });
    const bounds = { start: 0, end: 5 };

    // Non-primary mouse button is ignored.
    const valid = createFakeHandle({ rowHeight: 64 });
    const rightClick = createPointerEvent({
      pointerType: 'mouse',
      button: 2,
      currentTarget: valid.handle
    });
    reorder.start(rightClick.event, 1, bounds);
    expect(reorder.isDragging).toBe(false);
    expect(rightClick.preventDefault).not.toHaveBeenCalled();

    // Missing li ancestor is ignored.
    const orphan = createFakeHandle({ rowHeight: null });
    const orphanDown = createPointerEvent({ currentTarget: orphan.handle });
    reorder.start(orphanDown.event, 1, bounds);
    expect(reorder.isDragging).toBe(false);
    expect(orphanDown.preventDefault).not.toHaveBeenCalled();

    // Zero-height and negative-height rows exit cleanly without capturing pointer.
    for (const badHeight of [0, -10]) {
      const zero = createFakeHandle({ rowHeight: badHeight });
      const zeroDown = createPointerEvent({ currentTarget: zero.handle });
      reorder.start(zeroDown.event, 1, bounds);
      expect(reorder.isDragging).toBe(false);
      expect(zeroDown.preventDefault).not.toHaveBeenCalled();
      expect(zero.setPointerCapture).not.toHaveBeenCalled();
    }

    // setPointerCapture failure exits cleanly after preventing default/propagation.
    const failing = createFakeHandle({ rowHeight: 64, captureError: true });
    const failDown = createPointerEvent({ pointerId: 9, currentTarget: failing.handle });
    reorder.start(failDown.event, 1, bounds);
    expect(failDown.preventDefault).toHaveBeenCalledTimes(1);
    expect(failDown.stopPropagation).toHaveBeenCalledTimes(1);
    expect(failing.setPointerCapture).toHaveBeenCalledExactlyOnceWith(9);
    expect(reorder.isDragging).toBe(false);

    // Touch pointer with non-zero button starts normally, and a second concurrent start is ignored.
    const touchDown = createPointerEvent({
      pointerId: 3,
      pointerType: 'touch',
      button: -1,
      clientY: 200,
      currentTarget: valid.handle
    });
    reorder.start(touchDown.event, 2, bounds);
    expect(reorder.isDragging).toBe(true);
    expect(reorder.activePos).toBe(2);
    expect(reorder.target).toBe(2);
    expect(touchDown.preventDefault).toHaveBeenCalledTimes(1);
    expect(touchDown.stopPropagation).toHaveBeenCalledTimes(1);
    expect(valid.setPointerCapture).toHaveBeenCalledExactlyOnceWith(3);

    const secondDown = createPointerEvent({ pointerId: 4, currentTarget: valid.handle });
    reorder.start(secondDown.event, 0, bounds);
    expect(reorder.activePos).toBe(2);
    expect(secondDown.preventDefault).not.toHaveBeenCalled();
  });

  it('tracks pointer move, clamps target and dragged offset to bounds, and shifts sibling rows', () => {
    const raf = createFakeRaf();
    const scroller = createFakeScroller({ top: 0, bottom: 500 });
    const onCommit = vi.fn();
    const reorder = createDragReorder({ getScroller: () => scroller, onCommit });
    const { handle } = createFakeHandle({ rowHeight: 60 });

    // Sub-range bounds [2, 6) -> valid indices are 2, 3, 4, 5.
    reorder.start(
      createPointerEvent({ pointerId: 7, clientY: 200, currentTarget: handle }).event,
      3,
      { start: 2, end: 6 }
    );

    // Unrelated pointerId is ignored.
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 99, clientY: 320 }).event);
    expect(reorder.target).toBe(3);
    expect(reorder.offsetFor(3)).toBe(0);

    // Drag down by 100px (round(100/60) = 2 -> target = 5).
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 7, clientY: 300 }).event);
    expect(reorder.target).toBe(5);
    expect(reorder.offsetFor(2)).toBe(0);
    expect(reorder.offsetFor(3)).toBe(100);
    expect(reorder.offsetFor(4)).toBe(-60);
    expect(reorder.offsetFor(5)).toBe(-60);
    expect(reorder.offsetFor(6)).toBe(0);

    // Drag further past bottom bound: target clamps to 5 and dragged row clamps to +120px.
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 7, clientY: 440 }).event);
    expect(reorder.target).toBe(5);
    expect(reorder.offsetFor(3)).toBe(120);

    // Drag up past top bound: target clamps to 2, dragged row clamps to -60px, row 2 shifts down.
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 7, clientY: 80 }).event);
    expect(reorder.target).toBe(2);
    expect(reorder.offsetFor(2)).toBe(60);
    expect(reorder.offsetFor(3)).toBe(-60);
    expect(reorder.offsetFor(4)).toBe(0);
    expect(reorder.offsetFor(5)).toBe(0);

    // Commit on pointerup.
    reorder.end(createPointerEvent({ type: 'pointerup', pointerId: 7, clientY: 80 }).event);
    expect(reorder.isDragging).toBe(false);
    expect(reorder.activePos).toBeNull();
    expect(reorder.target).toBe(-1);
    expect(reorder.offsetFor(2)).toBe(0);
    expect(onCommit).toHaveBeenCalledExactlyOnceWith(3, 2);
    expect(raf.pendingCount()).toBe(0);
  });

  it('commits only on pointerup when target changed and resets without committing on pointercancel', () => {
    createFakeRaf();
    const scroller = createFakeScroller({ top: 0, bottom: 500 });
    const observedDuringCommit: { isDragging: boolean; activePos: number | null }[] = [];
    const onCommit = vi.fn((_from: number, _to: number) => {
      observedDuringCommit.push({
        isDragging: reorder.isDragging,
        activePos: reorder.activePos
      });
    });
    const reorder = createDragReorder({ getScroller: () => scroller, onCommit });
    const { handle } = createFakeHandle({ rowHeight: 50 });

    // No-op drop (same position) does not commit.
    reorder.start(
      createPointerEvent({ pointerId: 1, clientY: 200, currentTarget: handle }).event,
      1,
      { start: 0, end: 4 }
    );
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 1, clientY: 210 }).event);
    reorder.end(createPointerEvent({ type: 'pointerup', pointerId: 1, clientY: 210 }).event);
    expect(reorder.isDragging).toBe(false);
    expect(onCommit).not.toHaveBeenCalled();

    // Pointer cancel resets state without committing even when target changed.
    reorder.start(
      createPointerEvent({ pointerId: 2, clientY: 200, currentTarget: handle }).event,
      1,
      { start: 0, end: 4 }
    );
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 2, clientY: 310 }).event);
    expect(reorder.target).toBe(3);

    // Mismatched pointerId on end is ignored.
    reorder.end(createPointerEvent({ type: 'pointercancel', pointerId: 999 }).event);
    expect(reorder.isDragging).toBe(true);

    reorder.end(createPointerEvent({ type: 'pointercancel', pointerId: 2 }).event);
    expect(reorder.isDragging).toBe(false);
    expect(reorder.target).toBe(-1);
    expect(onCommit).not.toHaveBeenCalled();

    // Valid commit sees cleared drag state before onCommit runs.
    reorder.start(
      createPointerEvent({ pointerId: 3, clientY: 200, currentTarget: handle }).event,
      1,
      { start: 0, end: 4 }
    );
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 3, clientY: 260 }).event);
    reorder.end(createPointerEvent({ type: 'pointerup', pointerId: 3, clientY: 260 }).event);
    expect(onCommit).toHaveBeenCalledExactlyOnceWith(1, 2);
    expect(observedDuringCommit).toEqual([{ isDragging: false, activePos: null }]);
  });

  it('edge-scrolls near the bottom and top edges and stops when scrollTop hits its limit', () => {
    const raf = createFakeRaf();
    const scroller = createFakeScroller({
      top: 100,
      bottom: 400,
      scrollTop: 50,
      maxScrollTop: 70
    });
    const onCommit = vi.fn();
    const reorder = createDragReorder({
      getScroller: () => scroller,
      onCommit,
      edgeZone: 50,
      edgeSpeed: 10
    });
    const { handle } = createFakeHandle({ rowHeight: 20 });

    reorder.start(
      createPointerEvent({ pointerId: 5, clientY: 360, currentTarget: handle }).event,
      2,
      { start: 0, end: 10 }
    );

    // Move inside bottom edge zone (clientY 360 > 400 - 50 = 350).
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 5, clientY: 360 }).event);
    expect(raf.pendingCount()).toBe(1);

    // Second move while a frame is already pending does not double-schedule.
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 5, clientY: 365 }).event);
    expect(raf.pendingCount()).toBe(1);

    // Frame 1: scrollTop 50 -> 60, dy = (365 - 360) + (60 - 50) = 15, round(15/20) = 1 -> target 3.
    expect(raf.flushOne()).toBe(true);
    expect(scroller.scrollTop).toBe(60);
    expect(reorder.target).toBe(3);
    expect(raf.pendingCount()).toBe(1);

    // Frame 2: scrollTop 60 -> 70 (maxScrollTop), dy = 5 + 20 = 25, round(25/20) = 1 -> target 3.
    expect(raf.flushOne()).toBe(true);
    expect(scroller.scrollTop).toBe(70);
    expect(reorder.offsetFor(2)).toBe(25);
    expect(raf.pendingCount()).toBe(1);

    // Frame 3: scrollTop stays at 70, so loop stops without scheduling another frame.
    expect(raf.flushOne()).toBe(true);
    expect(scroller.scrollTop).toBe(70);
    expect(raf.pendingCount()).toBe(0);

    // Move into top edge zone (clientY 120 < 100 + 50 = 150) to scroll back up.
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 5, clientY: 120 }).event);
    expect(raf.pendingCount()).toBe(1);
    expect(raf.flushOne()).toBe(true);
    expect(scroller.scrollTop).toBe(60);
    expect(raf.pendingCount()).toBe(1);

    // Move into the middle: next frame sees delta === 0 and stops scheduling.
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 5, clientY: 250 }).event);
    expect(raf.flushOne()).toBe(true);
    expect(scroller.scrollTop).toBe(60);
    expect(raf.pendingCount()).toBe(0);
  });

  it('cancels pending edge-scroll animation frames on pointercancel and destroy without committing', () => {
    const raf = createFakeRaf();
    const scroller = createFakeScroller({ top: 0, bottom: 300, scrollTop: 100, maxScrollTop: 500 });
    const onCommit = vi.fn();
    const reorder = createDragReorder({ getScroller: () => scroller, onCommit });
    const { handle } = createFakeHandle({ rowHeight: 50 });

    // Cancel during active edge scroll.
    reorder.start(
      createPointerEvent({ pointerId: 11, clientY: 260, currentTarget: handle }).event,
      1,
      { start: 0, end: 5 }
    );
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 11, clientY: 280 }).event);
    expect(raf.pendingCount()).toBe(1);

    reorder.end(createPointerEvent({ type: 'pointercancel', pointerId: 11 }).event);
    expect(raf.cancelAnimationFrame).toHaveBeenCalledTimes(1);
    expect(raf.pendingCount()).toBe(0);
    expect(reorder.isDragging).toBe(false);
    expect(onCommit).not.toHaveBeenCalled();

    // Unmount (destroy) during active edge scroll.
    reorder.start(
      createPointerEvent({ pointerId: 12, clientY: 260, currentTarget: handle }).event,
      1,
      { start: 0, end: 5 }
    );
    reorder.move(createPointerEvent({ type: 'pointermove', pointerId: 12, clientY: 280 }).event);
    expect(raf.pendingCount()).toBe(1);

    reorder.destroy();
    expect(raf.cancelAnimationFrame).toHaveBeenCalledTimes(2);
    expect(raf.pendingCount()).toBe(0);
    expect(reorder.isDragging).toBe(false);
    expect(reorder.activePos).toBeNull();
    expect(reorder.target).toBe(-1);
    expect(onCommit).not.toHaveBeenCalled();
  });
});
