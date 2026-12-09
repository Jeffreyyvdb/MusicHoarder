export type LyricScrollAnchor = {
  index: number;
  offset: number;
};

type RectLike = {
  top: number;
  bottom: number;
};

type LineElementLike = {
  dataset: { lyricLine?: string };
  getBoundingClientRect: () => RectLike;
};

type ContainerLike = {
  scrollTop: number;
  getBoundingClientRect: () => { top: number };
  querySelectorAll: (selector: string) => Iterable<LineElementLike>;
  querySelector: (selector: string) => { getBoundingClientRect: () => { top: number } } | null;
};

/**
 * Find the first lyric line (`[data-lyric-line]`) whose bottom edge is below the container's top
 * edge, and record its index and top offset relative to the container viewport.
 */
export function captureTopVisibleLine(
  container: Pick<ContainerLike, 'getBoundingClientRect' | 'querySelectorAll'>
): LyricScrollAnchor | null {
  const containerTop = container.getBoundingClientRect().top;
  for (const el of container.querySelectorAll('[data-lyric-line]')) {
    const rect = el.getBoundingClientRect();
    if (rect.bottom > containerTop) {
      const raw = el.dataset.lyricLine;
      if (raw === undefined || raw === '') continue;
      const index = Number(raw);
      if (Number.isFinite(index)) {
        return { index, offset: rect.top - containerTop };
      }
    }
  }
  return null;
}

/**
 * Compute the `scrollTop` that restores `anchor.index` back to `anchor.offset` from the
 * container's top edge after line heights change (e.g. toggling pronunciation/translation lines).
 */
export function computeAnchoredScrollTop(
  container: Pick<ContainerLike, 'scrollTop' | 'getBoundingClientRect' | 'querySelector'>,
  anchor: LyricScrollAnchor
): number | null {
  const el = container.querySelector(`[data-lyric-line="${anchor.index}"]`);
  if (!el) return null;
  const containerTop = container.getBoundingClientRect().top;
  const currentOffset = el.getBoundingClientRect().top - containerTop;
  const delta = currentOffset - anchor.offset;
  if (Math.abs(delta) < 0.5) return null;
  return Math.max(0, container.scrollTop + delta);
}
