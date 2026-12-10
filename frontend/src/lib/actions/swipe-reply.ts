import {
  contentChildren,
  createHorizontalSwipe,
  resistedTravel,
  vibrateTick
} from '#lib/actions/horizontal-swipe.ts';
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
 * readers. The touch handling is shared with `swipeRow` via `createHorizontalSwipe`: touch events
 * rather than pointer events, `touch-action: pan-y pinch-zoom` so a vertical drag still scrolls, a
 * touch in the left-edge strip left to the installed app's edge swipe back, and the click a swipe's
 * lift would deliver swallowed. Nothing is added to the message until it is first swiped.
 */

export type SwipeReplyParams = {
  onreply: () => void;
  /** Off: no gesture and no styles. */
  disabled?: boolean;
};

/** Finger travel that arms the reply. */
export const COMMIT = 64;
/** Past the commit distance the message moves at this share of the finger's travel. */
const RESISTANCE = 0.3;
/** A release this fast (px/ms) replies from half the commit distance: a flick. */
const FLICK_VELOCITY = 0.4;
const SETTLE_MS = 300;
const ICON = 32;
/** The gap between the arrow and the bubble it trails. */
const GAP = 10;

const REPLY_SVG =
  '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.25" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M20 18v-2a4 4 0 0 0-4-4H4"/><path d="m9 17-5-5 5-5"/></svg>';

/** The finger's travel, as how far the message shows it: 1:1 to the commit point, then resisted. */
export function shownTravel(travel: number): number {
  return resistedTravel(travel, COMMIT, RESISTANCE);
}

export function swipeReply(
  node: HTMLElement,
  params: SwipeReplyParams
): { update(params: SwipeReplyParams): void; destroy(): void } {
  let options = params;
  /** Positions the arrow; `bubble` inside it fades and scales. */
  let rail: HTMLElement | null = null;
  let bubble: HTMLElement | null = null;
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  /** Where the anchor's leading edge sits in the message, at rest. */
  let lead = 0;

  function anchor(): HTMLElement {
    return (
      node.querySelector<HTMLElement>('[data-swipe-anchor]') ??
      contentChildren(node, rail)[0] ??
      node
    );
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
  function placeArrow() {
    ensureArrow();
    const box = node.getBoundingClientRect();
    const a = anchor().getBoundingClientRect();
    lead = a.left - box.left;
    if (rail) rail.style.top = `${a.top - box.top + a.height / 2 - ICON / 2}px`;
    // Translating an outgoing bubble past the edge must not widen the scroller under it.
    node.style.overflowX = 'clip';
  }

  function show(travel: number, armed: boolean, transition: string) {
    const px = shownTravel(travel);
    for (const child of contentChildren(node, rail)) {
      child.style.transition = transition;
      child.style.transform = px === 0 ? '' : `translateX(${px}px)`;
    }
    if (rail && bubble) {
      const x = Math.max(4, lead + px - ICON - GAP);
      rail.style.transition = transition;
      rail.style.transform = `translateX(${x}px)`;
      const p = Math.min(1, px / COMMIT);
      bubble.style.transition = transition ? `opacity 150ms ${EASE_OUT}` : '';
      bubble.style.opacity = String(p);
      if (!armed) bubble.style.transform = `scale(${0.5 + 0.4 * p})`;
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
    vibrateTick();
  }

  function settle(armed: boolean) {
    const reduced = prefersReducedMotion();
    show(0, armed, reduced ? '' : `transform ${SETTLE_MS}ms ${EASE_PRESENT}`);
    if (settleTimer) clearTimeout(settleTimer);
    settleTimer = setTimeout(
      () => {
        settleTimer = null;
        for (const child of contentChildren(node, rail)) child.style.transition = '';
        if (rail) rail.style.transition = '';
        node.style.overflowX = '';
      },
      reduced ? 0 : SETTLE_MS
    );
  }

  const swipe = createHorizontalSwipe(node, {
    sign: () => 1,
    commitDistance: () => COMMIT,
    isDisabled: () => Boolean(options.disabled),
    isBusy: () => settleTimer !== null,
    onDecide: placeArrow,
    onArmedChange(armed) {
      if (armed) pop();
    },
    onMove({ travel, armed }) {
      show(travel, armed, '');
    },
    onEnd({ travel, armed, vx, sinceLastMove, cancelled }) {
      // A finger that stopped before lifting is not a flick, whatever its last move was.
      const moving = sinceLastMove < 100;
      const flicked = moving && vx >= FLICK_VELOCITY && travel >= COMMIT / 2;
      if (!cancelled && (armed || flicked)) options.onreply();
      settle(armed);
    },
    onCancel({ armed }) {
      settle(armed);
    }
  });

  return {
    update(next) {
      options = next;
      swipe.update();
    },
    destroy() {
      if (settleTimer) clearTimeout(settleTimer);
      swipe.destroy();
    }
  };
}
