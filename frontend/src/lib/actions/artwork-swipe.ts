import { DRAG_SLOP } from '#lib/actions/drag-dismiss.ts';
import { createHorizontalSwipe } from '#lib/actions/horizontal-swipe.ts';
import { prefersReducedMotion } from '#lib/motion.ts';

type Step = 'next' | 'previous';

/** A deliberate flick toward the next cover or back toward the current one, in px/ms. */
const FLICK_SPEED = 0.5;

export type ArtworkSwipe = {
  songId: number | null;
  loadingSongId: number | null;
  onstart: () => void;
  hasPreview: (step: Step) => boolean;
  /** Run the transport command. Return true if the previewed cover is coming in. */
  onstep: (step: Step) => boolean;
  onrest: () => void;
};

/**
 * The rail is one page wide, with a cover on either side. Match dragDismiss's decision
 * point so a diagonal touch can't first pull the sheet and then skip the track too.
 */
export function artworkSwipe(rail: HTMLElement, options: ArtworkSwipe) {
  let width = 0;
  let offset = 0;
  let origin = 0;
  let goal = 0;
  let frame = 0;

  function paint(x: number) {
    offset = x;
    rail.style.transform = x === 0 ? '' : `translate3d(${x}px, 0, 0)`;
  }

  function rest() {
    // The browser may still be checking the stream. Hold the preview until it succeeds or fails.
    if (goal && options.loadingSongId !== null) return;
    goal = 0;
    paint(0);
    options.onrest();
  }

  function settle(target = 0, speed = 0) {
    cancelAnimationFrame(frame);
    frame = 0;
    goal = target;
    if (prefersReducedMotion() || offset === goal) {
      paint(goal);
      return rest();
    }

    // Critically damped spring, in px and ms. Solve from elapsed time so a dropped frame
    // during the track change doesn't slow the slide down. Limit the initial velocity to
    // what the remaining distance can absorb without overshooting the next cover.
    const delta = offset - goal;
    const rate = goal ? 0.024 : 0.035;
    const velocity = -Math.sign(delta) * Math.min(Math.max(0, speed), rate * Math.abs(delta));
    const start = performance.now();
    function advance(now: number) {
      const t = Math.max(0, now - start);
      const remaining = (delta + (velocity + rate * delta) * t) * Math.exp(-rate * t);
      if (Math.abs(remaining) < 0.5) {
        frame = 0;
        paint(goal);
        rest();
        return;
      }
      paint(goal + remaining);
      frame = requestAnimationFrame(advance);
    }
    frame = requestAnimationFrame(advance);
  }

  const swipe = createHorizontalSwipe(rail, {
    sign: () => 'both',
    slop: DRAG_SLOP,
    requireCancelable: true,
    // The preview and the loaded song can disagree until the browser accepts the new stream.
    isDisabled: () => options.songId === null || options.loadingSongId !== null,
    commitDistance: () => Math.max(48, width * 0.25),
    onDecide() {
      // Catch a settling cover at its current position, relative to the now-active song.
      cancelAnimationFrame(frame);
      frame = 0;
      origin = offset - goal;
      goal = 0;
      width = rail.getBoundingClientRect().width;
      options.onstart();
    },
    onMove({ sign, travel }) {
      const preview = options.hasPreview(sign < 0 ? 'next' : 'previous');
      const x = origin + sign * travel * (preview ? 1 : 0.2);
      paint(Math.max(-width, Math.min(width, x)));
    },
    onEnd({ sign, travel, armed, vx, sinceLastMove, cancelled }) {
      const velocity = sinceLastMove < 80 ? vx : 0;
      const flick = travel >= 28 && velocity >= FLICK_SPEED;
      const step = sign < 0 ? 'next' : 'previous';
      if (!cancelled && velocity > -FLICK_SPEED && (armed || flick) && options.onstep(step)) {
        settle(sign * width, velocity);
      } else {
        settle();
      }
    },
    onCancel: () => settle()
  });

  return {
    update(next: ArtworkSwipe) {
      if (next.songId !== options.songId) swipe.cancel();
      const pending = options.loadingSongId;
      options = next;
      swipe.update();
      if (!goal || next.loadingSongId !== null) return;
      // A failed probe leaves the old song loaded. Return from the visible offset, even
      // if the spring is still moving. A second copy of the same song can succeed.
      if (pending !== null && next.songId !== null && next.songId !== pending) settle();
      else if (!frame) rest();
    },
    destroy() {
      cancelAnimationFrame(frame);
      swipe.destroy();
    }
  };
}
