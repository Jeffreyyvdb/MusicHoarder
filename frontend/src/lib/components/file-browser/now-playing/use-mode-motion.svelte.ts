import { untrack } from 'svelte';
import { arrive, glide, type Stage } from './mode-motion.ts';

/** The parts of Now Playing's frame that its mode changes move. */
type ModeMotionElements = {
  asideEl?: HTMLElement;
  playerBlockEl?: HTMLElement;
  columnEl?: HTMLElement;
  middleEl?: HTMLElement;
  artEl?: HTMLElement;
  readoutEl?: HTMLElement;
  thumbEl?: HTMLElement;
};

/**
 * Mode changes, choreographed (`mode-motion.ts`), for the app's Now Playing and the share page's. At
 * lg the player glides between centred and left and the right column's view arrives. On a phone, and a
 * phone on its side, the new middle arrives, and the cover shrinks into the top bar's thumbnail or
 * grows back out of it.
 */
export function useModeMotion(frame: {
  stage: () => Stage;
  wide: () => boolean;
  elements: () => ModeMotionElements;
}): void {
  let moveFrom: DOMRect | undefined;
  let shownStage: Stage | undefined;
  let shownWide: boolean | undefined;
  $effect.pre(() => {
    const next = frame.stage();
    const isWide = frame.wide();
    untrack(() => {
      moveFrom = undefined;
      if (shownWide !== isWide || next === shownStage) return;
      const { playerBlockEl, artEl, thumbEl } = frame.elements();
      const from = shownStage === null ? (isWide ? playerBlockEl : artEl) : undefined;
      const to = next === null ? (isWide ? playerBlockEl : thumbEl) : undefined;
      moveFrom = (from ?? to)?.getBoundingClientRect();
    });
  });
  $effect(() => {
    const isWide = frame.wide();
    const next = frame.stage();
    untrack(() => {
      const { asideEl, playerBlockEl, columnEl, middleEl, artEl, readoutEl, thumbEl } =
        frame.elements();
      const changed = shownWide === isWide && next !== shownStage;
      if (isWide) {
        if (moveFrom && asideEl && playerBlockEl) glide(asideEl, playerBlockEl, moveFrom);
        if (changed && next && columnEl) arrive(columnEl, shownStage === null);
      } else if (changed) {
        const cover = next === null ? artEl : thumbEl;
        if (moveFrom && cover) glide(cover, cover, moveFrom);
        if (next === null && moveFrom && readoutEl) arrive(readoutEl, false);
        else if (middleEl) arrive(middleEl, false);
      }
      moveFrom = undefined;
      shownStage = next;
      shownWide = isWide;
    });
  });
}
