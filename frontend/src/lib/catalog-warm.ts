import type { Attachment } from 'svelte/attachments';
import { warmCatalogSong } from '#lib/api-client.ts';

// Finding a catalog song's audio takes a few seconds the first time. Asking for it as soon as a
// play looks likely hides most of that wait.

/** How long the server's answer is worth: asked again after this, the song may have expired there. */
const WARM_FOR_MS = 30 * 60_000;
/** A pointer that only crosses a row on its way elsewhere asks for nothing. */
const HOVER_MS = 150;

const askedAt = new Map<string, number>();

/** Asks the server to find a song's audio ahead of a play. Never throws, and tells nobody. */
export function warmCatalog(deezerId: string): void {
  const now = Date.now();
  if (now - (askedAt.get(deezerId) ?? -Infinity) < WARM_FOR_MS) return;
  askedAt.set(deezerId, now);
  warmCatalogSong(deezerId).then(
    ({ started }) => {
      if (!started) askedAt.delete(deezerId);
    },
    () => askedAt.delete(deezerId)
  );
}

/** Warms a row's song once a pointer rests on it, a finger lands on it or the keyboard reaches it. */
export function warmsOnIntent(deezerId: string | null | undefined): Attachment<HTMLElement> {
  return (node) => {
    if (!deezerId) return;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const warm = () => warmCatalog(deezerId);
    const enter = (event: PointerEvent) => {
      if (event.pointerType === 'mouse') timer = setTimeout(warm, HOVER_MS);
    };
    const leave = () => clearTimeout(timer);
    node.addEventListener('pointerenter', enter);
    node.addEventListener('pointerleave', leave);
    node.addEventListener('pointerdown', warm);
    node.addEventListener('focusin', warm);
    return () => {
      clearTimeout(timer);
      node.removeEventListener('pointerenter', enter);
      node.removeEventListener('pointerleave', leave);
      node.removeEventListener('pointerdown', warm);
      node.removeEventListener('focusin', warm);
    };
  };
}
