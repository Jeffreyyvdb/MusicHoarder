export interface ScrubOptions {
  count: number;
  index: number | null;
  onchange: (index: number | null) => void;
  /** Optional predicate for sparse series (e.g. skipping null gaps). Defaults to all indices. */
  isSelectable?: (index: number) => boolean;
  /** When true, resets selection to null when focus leaves the control. */
  clearOnBlur?: boolean;
}

function firstSelectable(count: number, isSelectable?: (index: number) => boolean): number | null {
  if (count < 1) return null;
  if (!isSelectable) return 0;
  for (let i = 0; i < count; i++) {
    if (isSelectable(i)) return i;
  }
  return null;
}

function lastSelectable(count: number, isSelectable?: (index: number) => boolean): number | null {
  if (count < 1) return null;
  if (!isSelectable) return count - 1;
  for (let i = count - 1; i >= 0; i--) {
    if (isSelectable(i)) return i;
  }
  return null;
}

export function indexAt(
  clientX: number,
  left: number,
  width: number,
  count: number,
  isSelectable?: (index: number) => boolean
): number | null {
  if (width <= 0 || count < 1) return null;
  const raw = Math.min(count - 1, Math.max(0, Math.floor(((clientX - left) / width) * count)));
  if (!isSelectable || isSelectable(raw)) return raw;

  const pos = Math.min(count - 1, Math.max(0, ((clientX - left) / width) * count - 0.5));
  let best: number | null = null;
  let bestDist = Infinity;
  for (let i = 0; i < count; i++) {
    if (!isSelectable(i)) continue;
    const dist = Math.abs(i - pos);
    if (dist < bestDist) {
      bestDist = dist;
      best = i;
    }
  }
  return best;
}

export function indexAfterKey(
  key: string,
  current: number | null,
  count: number,
  isSelectable?: (index: number) => boolean
): number | null | undefined {
  const last = lastSelectable(count, isSelectable);
  if (last === null) return undefined;

  switch (key) {
    case 'ArrowLeft':
    case 'ArrowDown': {
      if (current === null) return last;
      if (!isSelectable) return Math.max(0, current - 1);
      for (let i = Math.min(current - 1, count - 1); i >= 0; i--) {
        if (isSelectable(i)) return i;
      }
      return firstSelectable(count, isSelectable);
    }
    case 'ArrowRight':
    case 'ArrowUp': {
      if (current === null) return last;
      if (!isSelectable) return Math.min(count - 1, current + 1);
      for (let i = Math.max(current + 1, 0); i < count; i++) {
        if (isSelectable(i)) return i;
      }
      return last;
    }
    case 'Home':
      return firstSelectable(count, isSelectable);
    case 'End':
      return last;
    case 'Escape':
      return null;
    default:
      return undefined;
  }
}

export function scrub(node: HTMLElement, initial: ScrubOptions) {
  let options = initial;
  const touchAction = node.style.touchAction;
  node.style.touchAction = 'pan-y';
  const doc = node.ownerDocument ?? (typeof document !== 'undefined' ? document : null);
  let listeningForEscape = false;

  function at(event: PointerEvent): number | null {
    const box = node.getBoundingClientRect();
    return indexAt(event.clientX, box.left, box.width, options.count, options.isSelectable);
  }

  function onpointermove(event: PointerEvent) {
    if (event.pointerType === 'mouse' || event.buttons > 0) options.onchange(at(event));
  }
  function onpointerdown(event: PointerEvent) {
    options.onchange(at(event));
  }
  function onpointerleave(event: PointerEvent) {
    if (event.pointerType === 'mouse') options.onchange(null);
  }
  function onkeydown(event: KeyboardEvent) {
    if (event.key === 'Escape' && options.index === null) return;
    const next = indexAfterKey(event.key, options.index, options.count, options.isSelectable);
    if (next === undefined) return;
    event.preventDefault();
    if (event.key === 'Escape') event.stopPropagation?.();
    options.onchange(next);
  }
  function onDocumentKeydown(event: KeyboardEvent) {
    if (event.key !== 'Escape' || options.index === null) return;
    event.preventDefault();
    event.stopPropagation?.();
    options.onchange(null);
  }
  function syncEscapeListener() {
    if (!doc) return;
    const shouldListen = options.index !== null;
    if (shouldListen && !listeningForEscape) {
      doc.addEventListener('keydown', onDocumentKeydown, true);
      listeningForEscape = true;
    } else if (!shouldListen && listeningForEscape) {
      doc.removeEventListener('keydown', onDocumentKeydown, true);
      listeningForEscape = false;
    }
  }
  function onfocus() {
    if (options.index === null && node.matches(':focus-visible')) {
      const last = lastSelectable(options.count, options.isSelectable);
      if (last !== null) options.onchange(last);
    }
  }
  function onblur() {
    if (options.clearOnBlur && options.index !== null) {
      options.onchange(null);
    }
  }

  node.addEventListener('pointermove', onpointermove);
  node.addEventListener('pointerdown', onpointerdown);
  node.addEventListener('pointerleave', onpointerleave);
  node.addEventListener('keydown', onkeydown);
  node.addEventListener('focus', onfocus);
  node.addEventListener('blur', onblur);
  syncEscapeListener();

  return {
    update(next: ScrubOptions) {
      options = next;
      syncEscapeListener();
    },
    destroy() {
      if (doc && listeningForEscape) {
        doc.removeEventListener('keydown', onDocumentKeydown, true);
        listeningForEscape = false;
      }
      node.style.touchAction = touchAction;
      node.removeEventListener('pointermove', onpointermove);
      node.removeEventListener('pointerdown', onpointerdown);
      node.removeEventListener('pointerleave', onpointerleave);
      node.removeEventListener('keydown', onkeydown);
      node.removeEventListener('focus', onfocus);
      node.removeEventListener('blur', onblur);
    }
  };
}
