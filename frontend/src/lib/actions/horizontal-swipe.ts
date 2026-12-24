import { EDGE } from '#lib/actions/edge-swipe-back.ts';

/**
 * Shared touch tracking for row actions, chat replies and Now Playing artwork.
 *
 * Touch events rather than pointer events: `touch-action: pan-y pinch-zoom` still lets iOS scroll a
 * sideways swipe that drifts slightly down and cancel the pointer mid-gesture. A non-passive
 * `touchmove` holds the list still once the move reads as sideways, while a left-edge strip is left
 * to `edgeSwipeBack` for right-direction swipes, and the synthetic click delivered on lift is
 * swallowed so a swipe never also triggers the item's tap action.
 */

/** Movement before the gesture decides whether it is sideways (ours) or a scroll. */
export const SLOP = 10;
/** Window after a swipe lift during which the trailing synthetic click is swallowed. */
export const CLICK_SWALLOW_MS = 600;

export type SwipeSign = 1 | -1;

export type HorizontalSwipeMove = {
  /** Signed travel along the configured swipe direction (positive is forward). */
  travel: number;
  armed: boolean;
  sign: SwipeSign;
};

export type HorizontalSwipeEnd = HorizontalSwipeMove & {
  /** Release velocity along the swipe direction in px/ms (from the last two samples). */
  vx: number;
  /** Time in ms between the last touchmove sample and touchend/touchcancel. */
  sinceLastMove: number;
  /** True when ended via `touchcancel` rather than `touchend`. */
  cancelled: boolean;
};

export type HorizontalSwipeCancel = {
  travel: number;
  armed: boolean;
};

export type HorizontalSwipeConfig = {
  /** With 'both', sign follows the finger across the start point and travel is absolute. */
  sign: () => SwipeSign | 'both';
  /** Match an enclosing gesture's decision point when the two share a touch surface. */
  slop?: number;
  /** Yield to an already-scrolling browser. Row actions still accept a little scroll drift. */
  requireCancelable?: boolean;
  /** Travel distance in px at which the gesture becomes armed. */
  commitDistance: () => number;
  /** When true, no gestures start and `touchAction` is restored. */
  isDisabled?: () => boolean;
  /** When true (e.g. settling animation in flight), new touches are ignored. */
  isBusy?: () => boolean;
  /** Called when a valid single-finger touch starts (before slop/axis decision). */
  onStart?: () => void;
  /** Called once the gesture crosses the slop along the configured horizontal direction. */
  onDecide?: () => void;
  /** Called whenever `armed` flips during an active swipe. */
  onArmedChange?: (armed: boolean) => void;
  /** Called on every touchmove after the gesture has decided. */
  onMove: (state: HorizontalSwipeMove) => void;
  /** Called on `touchend` or `touchcancel` for a decided gesture. */
  onEnd: (state: HorizontalSwipeEnd) => void;
  /** Called when a decided gesture is aborted (second finger or disabled mid-swipe). */
  onCancel: (state: HorizontalSwipeCancel) => void;
};

export type HorizontalSwipeController = {
  /** Re-sync `touchAction` and cancel any active gesture if now disabled. */
  update(): void;
  /** Abort an active gesture (calling `onCancel` if it had decided). */
  cancel(): void;
  /** Remove all listeners, clear timers, and restore `touchAction`. */
  destroy(): void;
};

type ActiveGesture = {
  id: number;
  x0: number;
  y0: number;
  decided: boolean;
  sign: SwipeSign;
  travel: number;
  armed: boolean;
  /** The last sample, for the two-sample release velocity. */
  x: number;
  t: number;
  vx: number;
};

/** Finger travel mapped to visual offset: 1:1 up to `commit`, then resisted past it. */
export function resistedTravel(travel: number, commit: number, resistance: number): number {
  const t = Math.max(0, travel);
  return t <= commit ? t : commit + (t - commit) * resistance;
}

/** Triggers a brief haptic tick where supported, ignoring browsers that throw without activation. */
export function vibrateTick(ms = 10): void {
  try {
    navigator.vibrate?.(ms);
  } catch {
    // without a user activation some browsers throw; the swipe matters, not the tick
  }
}

/** Looks up a touch by its identifier in a TouchList. */
export function findTouch(touches: TouchList, id: number): Touch | null {
  for (const t of touches) if (t.identifier === id) return t;
  return null;
}

/** Returns a node's HTMLElement children excluding an injected indicator/panel element. */
export function contentChildren(node: HTMLElement, exclude: HTMLElement | null): HTMLElement[] {
  return Array.from(node.children).filter(
    (child): child is HTMLElement => child instanceof HTMLElement && child !== exclude
  );
}

/**
 * Attaches horizontal item-swipe touch handling, scroll locking, `touchAction` style management,
 * and post-swipe click swallowing to `node`.
 */
export function createHorizontalSwipe(
  node: HTMLElement,
  config: HorizontalSwipeConfig
): HorizontalSwipeController {
  let gesture: ActiveGesture | null = null;
  let swallowClick = false;
  let swallowTimer: ReturnType<typeof setTimeout> | null = null;
  let savedTouchAction = '';
  let styled = false;

  function applyStyles() {
    if (styled || config.isDisabled?.()) return;
    styled = true;
    savedTouchAction = node.style.touchAction;
    node.style.touchAction = 'pan-y pinch-zoom';
  }

  function restoreStyles() {
    if (!styled) return;
    styled = false;
    node.style.touchAction = savedTouchAction;
  }

  function armSwallowExpiry() {
    if (swallowTimer) clearTimeout(swallowTimer);
    swallowTimer = setTimeout(() => {
      swallowClick = false;
      swallowTimer = null;
    }, CLICK_SWALLOW_MS);
  }

  function cancel() {
    const g = gesture;
    gesture = null;
    if (g?.decided) config.onCancel({ travel: g.travel, armed: g.armed });
  }

  function onTouchStart(e: TouchEvent) {
    if (gesture) {
      // A second finger: a pinch or a scroll, not a swipe.
      cancel();
      return;
    }
    if (config.isDisabled?.() || e.touches.length !== 1) return;
    if (config.isBusy?.()) return;
    const touch = e.touches[0];
    // The installed app's edge swipe back owns a touch that starts at the left edge.
    if (config.sign() !== -1 && touch.clientX <= EDGE) return;
    swallowClick = false;
    config.onStart?.();
    gesture = {
      id: touch.identifier,
      x0: touch.clientX,
      y0: touch.clientY,
      decided: false,
      sign: 1,
      travel: 0,
      armed: false,
      x: touch.clientX,
      t: e.timeStamp,
      vx: 0
    };
  }

  function onTouchMove(e: TouchEvent) {
    const g = gesture;
    if (!g) return;
    if (e.touches.length > 1) return cancel();
    const touch = findTouch(e.changedTouches, g.id);
    if (!touch) return;
    const dx = touch.clientX - g.x0;
    const dy = touch.clientY - g.y0;
    const direction = config.sign();
    const sign = direction === 'both' ? (dx < 0 ? -1 : 1) : direction;
    const travel = dx * sign;
    if (!g.decided) {
      // Ours only when it moves sideways, the right way, before it moves down.
      const sideways = travel > 0 && Math.abs(dx) > Math.abs(dy);
      // iOS settles whether the whole touch may scroll on its first touchmove, so holding the list
      // still before the gesture decides is only safe for a move that is unmistakably sideways: a
      // vertical scroll whose first sample jitters a pixel the right way must still scroll.
      const clearlySideways = travel >= 4 && Math.abs(dx) >= 2 * Math.abs(dy);
      if (clearlySideways && e.cancelable) e.preventDefault();
      if (Math.hypot(dx, dy) < (config.slop ?? SLOP)) return;
      if (!sideways || (config.requireCancelable && !e.cancelable)) {
        gesture = null;
        return;
      }
      g.decided = true;
      config.onDecide?.();
    }
    if (e.cancelable) e.preventDefault();
    const dt = e.timeStamp - g.t;
    if (dt > 0) g.vx = ((touch.clientX - g.x) * sign) / dt;
    g.x = touch.clientX;
    g.t = e.timeStamp;
    g.sign = sign;
    g.travel = travel;
    const armed = travel >= config.commitDistance();
    if (armed !== g.armed) {
      g.armed = armed;
      config.onArmedChange?.(armed);
    }
    config.onMove({ travel, armed: g.armed, sign });
  }

  function onTouchEnd(e: TouchEvent) {
    const g = gesture;
    if (!g || !findTouch(e.changedTouches, g.id)) return;
    gesture = null;
    if (!g.decided) return;
    swallowClick = true;
    armSwallowExpiry();
    config.onEnd({
      sign: g.sign,
      travel: g.travel,
      armed: g.armed,
      vx: g.vx,
      sinceLastMove: e.timeStamp - g.t,
      cancelled: e.type !== 'touchend'
    });
  }

  function onClick(e: MouseEvent) {
    if (!swallowClick) return;
    swallowClick = false;
    e.preventDefault();
    e.stopImmediatePropagation();
  }

  node.addEventListener('touchstart', onTouchStart, { passive: true });
  node.addEventListener('touchmove', onTouchMove, { passive: false });
  node.addEventListener('touchend', onTouchEnd);
  node.addEventListener('touchcancel', onTouchEnd);
  node.addEventListener('click', onClick, true);
  applyStyles();

  return {
    update() {
      if (config.isDisabled?.()) {
        cancel();
        restoreStyles();
      } else {
        applyStyles();
      }
    },
    cancel,
    destroy() {
      if (swallowTimer) clearTimeout(swallowTimer);
      swallowTimer = null;
      gesture = null;
      node.removeEventListener('touchstart', onTouchStart);
      node.removeEventListener('touchmove', onTouchMove);
      node.removeEventListener('touchend', onTouchEnd);
      node.removeEventListener('touchcancel', onTouchEnd);
      node.removeEventListener('click', onClick, true);
      restoreStyles();
    }
  };
}
