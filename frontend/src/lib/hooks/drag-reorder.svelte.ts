/**
 * Svelte 5 runes controller for vertical pointer drag-to-reorder lists with container edge scrolling.
 *
 * Manages pointer capture, scroll-compensated vertical displacement, clamped target calculation,
 * sibling row offsets, and `requestAnimationFrame` edge scrolling. Callers bind the returned
 * handlers to a drag handle inside an `<li>` and register `$effect(() => () => reorder.destroy())`
 * so any pending animation frame is cancelled on unmount.
 */

export type DragReorderBounds = {
  /** Inclusive lower index of the reorderable range. */
  start: number;
  /** Exclusive upper index of the reorderable range. */
  end: number;
};

export type DragReorderOptions = {
  /** Returns the scrollable container element, or `null` before mount. */
  getScroller: () => HTMLElement | null;
  /** Called on `pointerup` when the clamped target index differs from the starting index. */
  onCommit: (from: number, to: number) => void;
  /** Distance in pixels from the scroller's top/bottom edge that triggers edge scrolling. */
  edgeZone?: number;
  /** Pixels scrolled per animation frame while the pointer is in the edge zone. */
  edgeSpeed?: number;
};

export interface DragReorderController {
  readonly isDragging: boolean;
  readonly activePos: number | null;
  readonly target: number;
  offsetFor(pos: number): number;
  start(e: PointerEvent, pos: number, bounds: DragReorderBounds): void;
  move(e: PointerEvent): void;
  end(e: PointerEvent): void;
  destroy(): void;
}

type ActiveDrag = {
  pos: number;
  start: number;
  end: number;
  pointerId: number;
  y0: number;
  scroll0: number;
  clientY: number;
  rowH: number;
};

const DEFAULT_EDGE_ZONE = 56;
const DEFAULT_EDGE_SPEED = 10;

export function createDragReorder(options: DragReorderOptions): DragReorderController {
  const {
    getScroller,
    onCommit,
    edgeZone = DEFAULT_EDGE_ZONE,
    edgeSpeed = DEFAULT_EDGE_SPEED
  } = options;

  let drag = $state<ActiveDrag | null>(null);
  /** Bumped when an edge scroll moves the list under a still finger (scrollTop is not reactive). */
  let scrollTick = $state(0);

  /** How far the dragged row has travelled: the finger, plus what the list scrolled under it. */
  const dragDy = $derived.by(() => {
    void scrollTick;
    return drag ? drag.clientY - drag.y0 + ((getScroller()?.scrollTop ?? 0) - drag.scroll0) : 0;
  });

  const target = $derived.by(() => {
    if (!drag) return -1;
    const raw = drag.pos + Math.round(dragDy / drag.rowH);
    return Math.min(drag.end - 1, Math.max(drag.start, raw));
  });

  // Near the scroller's top or bottom edge a drag scrolls the list, so a row can travel further
  // than the screen. Frames are asked for only while that is happening.
  let edgeFrame: number | null = null;

  function stopEdgeScroll() {
    if (edgeFrame !== null) cancelAnimationFrame(edgeFrame);
    edgeFrame = null;
  }

  function edgeScroll() {
    if (edgeFrame !== null || !drag || !getScroller()) return;
    const step = () => {
      edgeFrame = null;
      const scroller = getScroller();
      if (!drag || !scroller) return;
      const rect = scroller.getBoundingClientRect();
      const y = drag.clientY;
      let delta = 0;
      if (y < rect.top + edgeZone) delta = -edgeSpeed;
      else if (y > rect.bottom - edgeZone) delta = edgeSpeed;
      if (delta === 0) return;
      const before = scroller.scrollTop;
      scroller.scrollTop = before + delta;
      if (scroller.scrollTop === before) return;
      scrollTick += 1;
      edgeFrame = requestAnimationFrame(step);
    };
    edgeFrame = requestAnimationFrame(step);
  }

  /** How far a row is moved while a drag is on: the dragged one follows the finger. */
  function offsetFor(pos: number): number {
    if (!drag) return 0;
    const { rowH } = drag;
    if (pos === drag.pos) {
      const min = (drag.start - drag.pos) * rowH;
      const max = (drag.end - 1 - drag.pos) * rowH;
      return Math.min(max, Math.max(min, dragDy));
    }
    if (target > drag.pos && pos > drag.pos && pos <= target) return -rowH;
    if (target < drag.pos && pos < drag.pos && pos >= target) return rowH;
    return 0;
  }

  function start(e: PointerEvent, pos: number, bounds: DragReorderBounds) {
    if (drag || (e.pointerType === 'mouse' && e.button !== 0)) return;
    const handle = e.currentTarget as HTMLElement | null;
    const row = handle?.closest('li') ?? null;
    if (!handle || !row || row.offsetHeight <= 0) return;
    e.preventDefault();
    // Row-level swipe and long-press listeners live on the row; a handle drag is neither.
    e.stopPropagation();
    try {
      handle.setPointerCapture(e.pointerId);
    } catch {
      return;
    }
    drag = {
      pos,
      start: bounds.start,
      end: bounds.end,
      pointerId: e.pointerId,
      y0: e.clientY,
      scroll0: getScroller()?.scrollTop ?? 0,
      clientY: e.clientY,
      rowH: row.offsetHeight
    };
  }

  function move(e: PointerEvent) {
    if (!drag || e.pointerId !== drag.pointerId) return;
    drag.clientY = e.clientY;
    edgeScroll();
  }

  function end(e: PointerEvent) {
    if (!drag || e.pointerId !== drag.pointerId) return;
    const from = drag.pos;
    const to = target;
    drag = null;
    stopEdgeScroll();
    if (e.type === 'pointerup' && to >= 0 && to !== from) {
      onCommit(from, to);
    }
  }

  function destroy() {
    drag = null;
    stopEdgeScroll();
  }

  return {
    get isDragging() {
      return drag !== null;
    },
    get activePos() {
      return drag?.pos ?? null;
    },
    get target() {
      return target;
    },
    offsetFor,
    start,
    move,
    end,
    destroy
  };
}
