/**
 * Sonner's glass, for the root layout's Toaster. Every page renders inside the root layout, the
 * public ones included, so the glass engine is imported only once the theme is on
 * (public-shell-boundaries.test.ts holds the root layout to it).
 */
import type { Attachment } from 'svelte/attachments';
import { glassActive } from './glass-mode.svelte.ts';

export function glassToasts(): Attachment<HTMLOListElement> {
  return (list) => {
    if (!glassActive()) return;
    let undo: (() => void) | void = undefined;
    let gone = false;
    void import('./glass-overlay.svelte.ts').then(({ glassToasts: attach }) => {
      if (!gone) undo = attach()(list);
    });
    return () => {
      gone = true;
      undo?.();
    };
  };
}
