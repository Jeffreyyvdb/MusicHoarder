import { EDGE } from '#lib/actions/edge-swipe-back.ts';
import { EASE_OUT, prefersReducedMotion } from '#lib/motion.ts';

/**
 * `use:swipeRow` — swipe a list row sideways to run one action, the way Spotify adds a song to the
 * queue (swipe right) and iOS lists delete (swipe left).
 *
 * Touch only; a mouse never swipes. The row's content follows the finger and a coloured
 * panel opens behind it on the side it came from, carrying the action's icon. Past the commit
 * distance the icon grows (and the haptic engine ticks where there is one); letting go there runs
 * `onswipe`. `leading` swipes spring back with a check in the panel, since the row stays where it
 * is; `trailing` ones (a removal) slide the row out first, since it is about to go. A `quiet` swipe
 * (a chat message's swipe to reply) has no fill and no check: only the icon shows behind the row,
 * and it springs straight back, since what it opens shows that it worked.
 *
 * A swipe is only ever a shortcut: every row that has one keeps a visible twin (a menu item, a
 * button), because a gesture is never discoverable alone and a screen reader cannot perform it.
 *
 * The gesture never fights the page: the row takes `touch-action: pan-y pinch-zoom`, so a vertical
 * drag scrolls the list as before and only a sideways one is ours, and a touch that starts in the
 * left-edge strip is left to the installed app's edge swipe back (`edgeSwipeBack`). It swallows the
 * click a swipe's lift would otherwise deliver, so a swipe never also plays the row.
 *
 * Touch events rather than pointer events, for the reason `edgeSwipeBack` gives: `pan-y` still lets
 * iOS scroll a sideways swipe that drifts a little down, and once it does it cancels the pointer
 * from under us, so the row snapped back halfway. A non-passive touchmove holds the list still
 * from the moment the move reads as sideways.
 *
 * Nothing is added to the row until it is first swiped: lists build one of these per row.
 */

export type SwipeRowParams = {
  /** `leading`: swipe right, the panel opens on the left. `trailing`: swipe left. */
  side: 'leading' | 'trailing';
  /** The panel's fill: the app's accent, destructive red, or none with a muted icon. */
  tone: 'primary' | 'destructive' | 'quiet';
  /** The panel's icon, as an inline SVG string (aria-hidden; the action is announced elsewhere). */
  icon: string;
  onswipe: () => void;
  /** The commit distance in pixels, where a quarter of the row is too far to travel. */
  commitAt?: number;
  /** Off: no gesture and no styles. */
  disabled?: boolean;
};

/** Movement before the gesture decides whether it is sideways (ours) or a scroll. */
const SLOP = 10;
/** The commit distance: a quarter of the row, never less than this. */
const MIN_COMMIT = 80;
const COMMIT_FRACTION = 0.25;
/** Past the commit distance the row moves at this share of the finger's travel. */
const RESISTANCE = 0.35;
const SETTLE_MS = 220;
/** How long the check rests in a committed leading panel before the row springs back. */
const CONFIRM_MS = 280;
const CLICK_SWALLOW_MS = 600;

const CHECK_SVG =
  '<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M20 6 9 17l-5-5"/></svg>';

const TONES = {
  primary: { background: 'var(--primary)', color: 'var(--primary-foreground)' },
  destructive: { background: 'var(--destructive)', color: 'white' },
  quiet: { background: 'transparent', color: 'var(--muted-foreground)' }
} satisfies Record<SwipeRowParams['tone'], { background: string; color: string }>;

type Gesture = {
  id: number;
  x0: number;
  y0: number;
  decided: boolean;
  dx: number;
  width: number;
  armed: boolean;
};

export function swipeRow(
  node: HTMLElement,
  params: SwipeRowParams
): { update(params: SwipeRowParams): void; destroy(): void } {
  let options = params;
  let gesture: Gesture | null = null;
  let panel: HTMLElement | null = null;
  let iconEl: HTMLElement | null = null;
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  let swallowClick = false;
  let swallowTimer: ReturnType<typeof setTimeout> | null = null;
  let savedTouchAction = '';
  let styled = false;

  const sign = () => (options.side === 'leading' ? 1 : -1);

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

  /** The row's own children: what slides. The panel stays put behind them. */
  function content(): HTMLElement[] {
    return Array.from(node.children).filter(
      (child): child is HTMLElement => child instanceof HTMLElement && child !== panel
    );
  }

  function ensurePanel(): HTMLElement {
    if (panel) return panel;
    // The row must clip the panel and anchor it; most rows already are positioned.
    if (getComputedStyle(node).position === 'static') node.style.position = 'relative';
    node.style.overflow = 'hidden';
    panel = document.createElement('div');
    panel.setAttribute('aria-hidden', 'true');
    panel.dataset.swipePanel = '';
    Object.assign(panel.style, {
      position: 'absolute',
      top: '0',
      bottom: '0',
      width: '0px',
      display: 'flex',
      alignItems: 'center',
      overflow: 'hidden',
      pointerEvents: 'none',
      color: 'white',
      zIndex: '0'
    });
    iconEl = document.createElement('span');
    Object.assign(iconEl.style, {
      display: 'grid',
      placeItems: 'center',
      flexShrink: '0',
      width: '72px',
      transition: `transform 150ms ${EASE_OUT}`
    });
    panel.append(iconEl);
    node.prepend(panel);
    return panel;
  }

  function dressPanel() {
    const el = ensurePanel();
    const leading = options.side === 'leading';
    el.style.left = leading ? '0' : '';
    el.style.right = leading ? '' : '0';
    el.style.justifyContent = leading ? 'flex-start' : 'flex-end';
    el.style.background = TONES[options.tone].background;
    el.style.color = TONES[options.tone].color;
    if (iconEl) {
      iconEl.innerHTML = options.icon;
      iconEl.style.transform = 'scale(0.85)';
    }
  }

  function setOffset(px: number, transition: string) {
    for (const child of content()) {
      child.style.transition = transition;
      child.style.transform = px === 0 ? '' : `translateX(${px}px)`;
    }
    if (panel) {
      panel.style.transition = transition ? transition.replaceAll('transform', 'width') : '';
      panel.style.width = `${Math.abs(px)}px`;
    }
  }

  function commitDistance(width: number) {
    return options.commitAt ?? Math.max(MIN_COMMIT, width * COMMIT_FRACTION);
  }

  /** The finger's travel, as how far the row shows it: 1:1 to the commit point, then resisted. */
  function shown(travel: number, width: number) {
    const commit = commitDistance(width);
    const t = Math.max(0, travel);
    return t <= commit ? t : commit + (t - commit) * RESISTANCE;
  }

  function tick() {
    try {
      navigator.vibrate?.(10);
    } catch {
      // without a user activation some browsers throw; the swipe matters, not the tick
    }
  }

  function settle(after?: () => void) {
    const reduced = prefersReducedMotion();
    const transition = reduced ? '' : `transform ${SETTLE_MS}ms ${EASE_OUT}`;
    setOffset(0, transition);
    if (settleTimer) clearTimeout(settleTimer);
    settleTimer = setTimeout(
      () => {
        settleTimer = null;
        for (const child of content()) child.style.transition = '';
        if (panel) panel.style.transition = '';
        after?.();
      },
      reduced ? 0 : SETTLE_MS
    );
  }

  function commit(g: Gesture) {
    swallowClick = true;
    if (options.tone === 'quiet') {
      options.onswipe();
      settle();
      return;
    }
    if (options.side === 'leading') {
      // The row stays: show that it worked, then spring back.
      if (iconEl) {
        iconEl.innerHTML = CHECK_SVG;
        iconEl.style.transform = 'scale(1)';
      }
      options.onswipe();
      if (settleTimer) clearTimeout(settleTimer);
      settleTimer = setTimeout(() => settle(), prefersReducedMotion() ? 0 : CONFIRM_MS);
      return;
    }
    // The row is about to go: slide it the rest of the way out, then let the list remove it. The
    // offsets are cleared before that, since a keyed list may reuse this element for the next row.
    const reduced = prefersReducedMotion();
    if (reduced) {
      setOffset(0, '');
      options.onswipe();
      return;
    }
    setOffset(-g.width, `transform ${SETTLE_MS}ms ${EASE_OUT}`);
    if (settleTimer) clearTimeout(settleTimer);
    settleTimer = setTimeout(() => {
      settleTimer = null;
      setOffset(0, '');
      options.onswipe();
    }, SETTLE_MS);
  }

  function track(touches: TouchList, id: number): Touch | null {
    for (const t of touches) if (t.identifier === id) return t;
    return null;
  }

  function cancel() {
    const g = gesture;
    gesture = null;
    if (g?.decided) settle();
  }

  function onTouchStart(e: TouchEvent) {
    if (gesture) {
      // A second finger: a pinch or a scroll, not a swipe.
      cancel();
      return;
    }
    if (options.disabled || e.touches.length !== 1) return;
    if (settleTimer) return; // still settling from the last one
    const touch = e.touches[0];
    // The installed app's edge swipe back owns a touch that starts at the left edge.
    if (options.side === 'leading' && touch.clientX <= EDGE) return;
    swallowClick = false;
    gesture = {
      id: touch.identifier,
      x0: touch.clientX,
      y0: touch.clientY,
      decided: false,
      dx: 0,
      width: node.getBoundingClientRect().width,
      armed: false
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
      // Ours only when it moves sideways, the right way, before it moves down.
      const sideways = Math.sign(dx) === sign() && Math.abs(dx) > Math.abs(dy);
      // iOS settles whether the whole touch may scroll on its first touchmove, so holding the list
      // still before the gesture decides is only safe for a move that is unmistakably sideways: a
      // vertical scroll whose first sample jitters a pixel the right way must still scroll.
      const clearlySideways = dx * sign() >= 4 && Math.abs(dx) >= 2 * Math.abs(dy);
      if (clearlySideways && e.cancelable) e.preventDefault();
      if (Math.hypot(dx, dy) < SLOP) return;
      if (!sideways) {
        gesture = null;
        return;
      }
      g.decided = true;
      dressPanel();
    }
    if (e.cancelable) e.preventDefault();
    g.dx = dx;
    const travel = dx * sign();
    const armed = travel >= commitDistance(g.width);
    if (armed !== g.armed) {
      g.armed = armed;
      if (iconEl) iconEl.style.transform = armed ? 'scale(1.15)' : 'scale(0.85)';
      if (armed) tick();
    }
    setOffset(shown(travel, g.width) * sign(), '');
  }

  function onTouchEnd(e: TouchEvent) {
    const g = gesture;
    if (!g || !track(e.changedTouches, g.id)) return;
    gesture = null;
    if (!g.decided) return;
    swallowClick = true;
    armSwallowExpiry();
    if (g.armed && e.type === 'touchend') commit(g);
    else settle();
  }

  function armSwallowExpiry() {
    if (swallowTimer) clearTimeout(swallowTimer);
    swallowTimer = setTimeout(() => {
      swallowClick = false;
      swallowTimer = null;
    }, CLICK_SWALLOW_MS);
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
