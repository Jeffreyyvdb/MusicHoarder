import { EDGE } from '#lib/actions/edge-swipe-back.ts';
import { EASE_OUT, EASE_PRESENT, prefersReducedMotion } from '#lib/motion.ts';

/**
 * `use:swipeReply` — swipe a chat message right to reply to it, as in WhatsApp.
 *
 * The message follows the finger 1:1 up to the commit distance and with resistance past it. A reply
 * arrow rides just behind the bubble's leading edge (the child marked `data-swipe-anchor`), growing
 * in and fading up with the travel, so it shows how far there is to go; at the commit distance it
 * pops and the haptic engine ticks where there is one. Letting go there, or flicking, runs
 * `onreply`, and the message springs back either way: the reply bar opening over the composer is
 * what shows it worked.
 *
 * Touch only, and only a shortcut: the message keeps a reply button for a mouse and for screen
 * readers. The touch handling follows `swipeRow`'s, for the reasons it gives: touch events rather
 * than pointer events, `touch-action: pan-y pinch-zoom` so a vertical drag still scrolls, a touch in
 * the left-edge strip left to the installed app's edge swipe back, and the click a swipe's lift
 * would deliver swallowed. Nothing is added to the message until it is first swiped.
 */

export type SwipeReplyParams = {
  onreply: () => void;
  /** Off: no gesture and no styles. */
  disabled?: boolean;
};

/** Movement before the gesture decides whether it is sideways (ours) or a scroll. */
const SLOP = 10;
/** Finger travel that arms the reply. */
export const COMMIT = 64;
/** Past the commit distance the message moves at this share of the finger's travel. */
const RESISTANCE = 0.3;
/** A release this fast (px/ms) replies from half the commit distance: a flick. */
const FLICK_VELOCITY = 0.4;
const SETTLE_MS = 300;
const CLICK_SWALLOW_MS = 600;
const ICON = 32;
/** The gap between the arrow and the bubble it trails. */
const GAP = 10;

const REPLY_SVG =
  '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M20 18v-2a4 4 0 0 0-4-4H4"/><path d="m9 17-5-5 5-5"/></svg>';

type Gesture = {
  id: number;
  x0: number;
  y0: number;
  decided: boolean;
  travel: number;
  armed: boolean;
  /** The last two samples, for the release velocity. */
  x: number;
  t: number;
  vx: number;
  /** Where the anchor's leading edge sits in the message, at rest. */
  lead: number;
};

/** The finger's travel, as how far the message shows it: 1:1 to the commit point, then resisted. */
export function shownTravel(travel: number): number {
  const t = Math.max(0, travel);
  return t <= COMMIT ? t : COMMIT + (t - COMMIT) * RESISTANCE;
}

export function swipeReply(
  node: HTMLElement,
  params: SwipeReplyParams
): { update(params: SwipeReplyParams): void; destroy(): void } {
  let options = params;
  let gesture: Gesture | null = null;
  /** Positions the arrow; `bubble` inside it fades and scales. */
  let rail: HTMLElement | null = null;
  let bubble: HTMLElement | null = null;
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  let swallowClick = false;
  let swallowTimer: ReturnType<typeof setTimeout> | null = null;
  let savedTouchAction = '';
  let styled = false;

  function applyStyles() {
    if (styled || options.disabled) return;
    styled = true;
    savedTouchAction = node.style.touchAction;
    node.style.touchAction = 'pan-y pinch-zoom';
  }

  function restoreStyles() {
    if (!styled) return;
    styled = false;
    node.style.touchAction = savedTouchAction;
  }

  /** What slides: the message's own children, not the arrow. */
  function content(): HTMLElement[] {
    return Array.from(node.children).filter(
      (child): child is HTMLElement => child instanceof HTMLElement && child !== rail
    );
  }

  function anchor(): HTMLElement {
    return node.querySelector<HTMLElement>('[data-swipe-anchor]') ?? content()[0] ?? node;
  }

  function ensureArrow() {
    if (rail && bubble) return;
    if (getComputedStyle(node).position === 'static') node.style.position = 'relative';
    rail = document.createElement('div');
    rail.setAttribute('aria-hidden', 'true');
    Object.assign(rail.style, {
      position: 'absolute',
      left: '0',
      top: '0',
      pointerEvents: 'none'
    });
    bubble = document.createElement('div');
    Object.assign(bubble.style, {
      display: 'grid',
      placeItems: 'center',
      width: `${ICON}px`,
      height: `${ICON}px`,
      borderRadius: '9999px',
      background: 'var(--secondary)',
      color: 'var(--foreground)',
      opacity: '0',
      transform: 'scale(0.5)'
    });
    bubble.innerHTML = REPLY_SVG;
    rail.append(bubble);
    node.prepend(rail);
  }

  /** Measures the bubble at rest and parks the arrow behind it, vertically centred on it. */
  function placeArrow(g: Gesture) {
    ensureArrow();
    const box = node.getBoundingClientRect();
    const a = anchor().getBoundingClientRect();
    g.lead = a.left - box.left;
    if (rail) rail.style.top = `${a.top - box.top + a.height / 2 - ICON / 2}px`;
    // Translating an outgoing bubble past the edge must not widen the scroller under it.
    node.style.overflowX = 'clip';
  }

  function show(g: Gesture, transition: string) {
    const px = shownTravel(g.travel);
    for (const child of content()) {
      child.style.transition = transition;
      child.style.transform = px === 0 ? '' : `translateX(${px}px)`;
    }
    if (rail && bubble) {
      const x = Math.max(4, g.lead + px - ICON - GAP);
      rail.style.transition = transition;
      rail.style.transform = `translateX(${x}px)`;
      const p = Math.min(1, px / COMMIT);
      bubble.style.transition = transition ? `opacity 150ms ${EASE_OUT}` : '';
      bubble.style.opacity = String(p);
      if (!g.armed) bubble.style.transform = `scale(${0.5 + 0.4 * p})`;
    }
  }

  function pop() {
    if (!bubble) return;
    bubble.style.transform = 'scale(1)';
    if (!prefersReducedMotion() && typeof bubble.animate === 'function') {
      bubble.animate(
        [{ transform: 'scale(0.9)' }, { transform: 'scale(1.18)' }, { transform: 'scale(1)' }],
        {
          duration: 260,
          easing: EASE_OUT
        }
      );
    }
    try {
      navigator.vibrate?.(10);
    } catch {
      // without a user activation some browsers throw; the swipe matters, not the tick
    }
  }

  function settle(g: Gesture) {
    const reduced = prefersReducedMotion();
    g.travel = 0;
    show(g, reduced ? '' : `transform ${SETTLE_MS}ms ${EASE_PRESENT}`);
    if (settleTimer) clearTimeout(settleTimer);
    settleTimer = setTimeout(
      () => {
        settleTimer = null;
        for (const child of content()) child.style.transition = '';
        if (rail) rail.style.transition = '';
        node.style.overflowX = '';
      },
      reduced ? 0 : SETTLE_MS
    );
  }

  function track(touches: TouchList, id: number): Touch | null {
    for (const t of touches) if (t.identifier === id) return t;
    return null;
  }

  function cancel() {
    const g = gesture;
    gesture = null;
    if (g?.decided) settle(g);
  }

  function onTouchStart(e: TouchEvent) {
    if (gesture) {
      // A second finger: a pinch or a scroll, not a swipe.
      cancel();
      return;
    }
    if (options.disabled || e.touches.length !== 1) return;
    if (settleTimer) return; // still springing back from the last one
    const touch = e.touches[0];
    // The installed app's edge swipe back owns a touch that starts at the left edge.
    if (touch.clientX <= EDGE) return;
    swallowClick = false;
    gesture = {
      id: touch.identifier,
      x0: touch.clientX,
      y0: touch.clientY,
      decided: false,
      travel: 0,
      armed: false,
      x: touch.clientX,
      t: e.timeStamp,
      vx: 0,
      lead: 0
    };
  }

  function onTouchMove(e: TouchEvent) {
    const g = gesture;
    if (!g) return;
    const touch = track(e.changedTouches, g.id);
    if (!touch) return;
    const dx = touch.clientX - g.x0;
    const dy = touch.clientY - g.y0;
    if (!g.decided) {
      // Hold the list still only for a move that is unmistakably sideways (see swipeRow).
      const clearlySideways = dx >= 4 && Math.abs(dx) >= 2 * Math.abs(dy);
      if (clearlySideways && e.cancelable) e.preventDefault();
      if (Math.hypot(dx, dy) < SLOP) return;
      if (!(dx > 0 && Math.abs(dx) > Math.abs(dy))) {
        gesture = null;
        return;
      }
      g.decided = true;
      placeArrow(g);
    }
    if (e.cancelable) e.preventDefault();
    const dt = e.timeStamp - g.t;
    if (dt > 0) g.vx = (touch.clientX - g.x) / dt;
    g.x = touch.clientX;
    g.t = e.timeStamp;
    g.travel = dx;
    const armed = dx >= COMMIT;
    if (armed !== g.armed) {
      g.armed = armed;
      if (armed) pop();
    }
    show(g, '');
  }

  function onTouchEnd(e: TouchEvent) {
    const g = gesture;
    if (!g || !track(e.changedTouches, g.id)) return;
    gesture = null;
    if (!g.decided) return;
    swallowClick = true;
    if (swallowTimer) clearTimeout(swallowTimer);
    swallowTimer = setTimeout(() => {
      swallowClick = false;
      swallowTimer = null;
    }, CLICK_SWALLOW_MS);
    // A finger that stopped before lifting is not a flick, whatever its last move was.
    const moving = e.timeStamp - g.t < 100;
    const flicked = moving && g.vx >= FLICK_VELOCITY && g.travel >= COMMIT / 2;
    if (e.type === 'touchend' && (g.armed || flicked)) options.onreply();
    settle(g);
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
    update(next) {
      options = next;
      if (next.disabled) {
        cancel();
        restoreStyles();
      } else {
        applyStyles();
      }
    },
    destroy() {
      if (settleTimer) clearTimeout(settleTimer);
      if (swallowTimer) clearTimeout(swallowTimer);
      node.removeEventListener('touchstart', onTouchStart);
      node.removeEventListener('touchmove', onTouchMove);
      node.removeEventListener('touchend', onTouchEnd);
      node.removeEventListener('touchcancel', onTouchEnd);
      node.removeEventListener('click', onClick, true);
      restoreStyles();
    }
  };
}
