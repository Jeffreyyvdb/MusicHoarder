import { FLING_VELOCITY_PX_S } from '#lib/viewport-fill.ts';

export { FLING_VELOCITY_PX_S };

/** Default number of extra items mounted above and below the viewport. */
export const DEFAULT_OVERSCAN = 8;

/** Reduced overscan while the list is being flung past `FLING_VELOCITY_PX_S`. */
export const FLING_OVERSCAN = 2;

/**
 * Fixed slot height for one `InboxQueueRow`:
 * - Compact (phone): 60pt minimum, scaling with Dynamic Type so two lines of text never clip.
 * - Desktop: 56px dense row (40px cover + 16px vertical padding) + 2px inter-row gap = 58px.
 */
export function inboxRowHeight(compact: boolean, typeScale: number): number {
  const scale = Number.isFinite(typeScale) && typeScale > 0 ? typeScale : 1;
  return compact ? Math.max(60, Math.round(60 * scale)) : 58;
}

/**
 * Fixed height for one Tag Review album group header, matching
 * `compactListClass` (`20px + 1.125rem * --mh-dt`) and `desktopListClass` (`28px`).
 */
export function inboxAlbumHeaderHeight(compact: boolean, typeScale: number): number {
  const scale = Number.isFinite(typeScale) && typeScale > 0 ? typeScale : 1;
  return compact ? Math.round(20 + 18 * scale) : 28;
}

export type VirtualLayout =
  | {
      readonly uniform: true;
      readonly count: number;
      readonly stride: number;
      readonly totalHeight: number;
    }
  | {
      readonly uniform: false;
      readonly count: number;
      readonly offsets: Float64Array;
      readonly totalHeight: number;
    };

/**
 * Precomputes exact vertical offsets for a fixed-height virtual list.
 * - Uniform height (`number`): O(1) space and O(1) index math.
 * - Typed fixed heights (`(item) => number`): single O(N) prefix-sum pass in a `Float64Array`
 *   so window slicing and active-header lookup stay O(log N) with zero DOM measurement.
 */
export function buildVirtualLayout<T>(
  items: readonly T[],
  itemHeight: number | ((item: T) => number)
): VirtualLayout {
  const count = items.length;
  if (typeof itemHeight === 'number') {
    const stride = Math.max(1, itemHeight);
    return {
      uniform: true,
      count,
      stride,
      totalHeight: count * stride
    };
  }

  const offsets = new Float64Array(count + 1);
  let y = 0;
  for (let i = 0; i < count; i++) {
    offsets[i] = y;
    y += Math.max(1, itemHeight(items[i]));
  }
  offsets[count] = y;
  return {
    uniform: false,
    count,
    offsets,
    totalHeight: y
  };
}

export function itemTopOf(layout: VirtualLayout, index: number): number {
  if (layout.uniform) return index * layout.stride;
  return layout.offsets[index] ?? 0;
}

export function itemHeightOf(layout: VirtualLayout, index: number): number {
  if (layout.uniform) return layout.stride;
  return (layout.offsets[index + 1] ?? 0) - (layout.offsets[index] ?? 0);
}

/**
 * Returns the index of the item covering `offset` (px from the top of the spacer),
 * clamped to `[0, count - 1]`, or `-1` for an empty list.
 */
export function findItemIndexAtOffset(layout: VirtualLayout, offset: number): number {
  if (layout.count === 0) return -1;
  if (offset <= 0) return 0;
  if (offset >= layout.totalHeight) return layout.count - 1;

  if (layout.uniform) {
    return Math.min(layout.count - 1, Math.floor(offset / layout.stride));
  }

  // Binary search for the largest `i` with `offsets[i] <= offset`.
  const { offsets } = layout;
  let lo = 0;
  let hi = layout.count - 1;
  while (lo < hi) {
    const mid = (lo + hi + 1) >>> 1;
    if (offsets[mid] <= offset) lo = mid;
    else hi = mid - 1;
  }
  return lo;
}

export type VirtualWindow = {
  readonly startIndex: number;
  readonly endIndex: number;
};

/**
 * Computes the inclusive-start, exclusive-end slice `[startIndex, endIndex)` of items
 * to mount for the current scroll position, spacer offset, viewport height, and overscan.
 */
export function computeVirtualWindow(
  layout: VirtualLayout,
  scrollTop: number,
  headerH: number,
  viewportH: number,
  overscan: number
): VirtualWindow {
  if (layout.count === 0) return { startIndex: 0, endIndex: 0 };

  const relTop = scrollTop - headerH;
  const relBottom = relTop + Math.max(0, viewportH);

  if (layout.uniform) {
    const startIndex = Math.max(0, Math.floor(relTop / layout.stride) - overscan);
    const endIndex = Math.min(
      layout.count,
      Math.max(0, Math.ceil(relBottom / layout.stride)) + overscan
    );
    return { startIndex, endIndex };
  }

  const firstVisible = relTop <= 0 ? 0 : findItemIndexAtOffset(layout, relTop);
  const lastVisible =
    relBottom <= 0 ? -1 : findItemIndexAtOffset(layout, Math.max(0, relBottom - 0.001));
  const startIndex = Math.max(0, firstVisible - overscan);
  const endIndex = Math.min(layout.count, lastVisible + 1 + overscan);
  return { startIndex, endIndex };
}

export type ScrollAlign = 'nearest' | 'start' | 'center';

/**
 * Computes the target `scrollTop` needed to bring `index` into view, accounting for any
 * sticky header inset at the top of the scroller. Returns `null` if the item is already
 * fully visible (when `align === 'nearest'`) or if `index` is out of range.
 */
export function computeScrollTargetForIndex(
  layout: VirtualLayout,
  index: number,
  headerH: number,
  currentScrollTop: number,
  viewportH: number,
  stickyInset = 0,
  align: ScrollAlign = 'nearest'
): number | null {
  if (index < 0 || index >= layout.count) return null;

  const itemTop = headerH + itemTopOf(layout, index);
  const itemH = itemHeightOf(layout, index);
  const itemBottom = itemTop + itemH;
  const visibleTop = currentScrollTop + stickyInset;
  const visibleBottom = currentScrollTop + viewportH;
  const maxScrollTop = Math.max(0, headerH + layout.totalHeight - viewportH);

  let raw: number;
  if (align === 'nearest') {
    if (itemTop >= visibleTop && itemBottom <= visibleBottom) return null;
    raw = itemTop < visibleTop ? itemTop - stickyInset : itemBottom - viewportH;
  } else if (align === 'start') {
    raw = itemTop - stickyInset;
  } else {
    raw = itemTop - stickyInset - Math.max(0, viewportH - stickyInset - itemH) / 2;
  }

  return Math.max(0, Math.min(maxScrollTop, Math.round(raw)));
}

export type AlbumGroupLike<T extends { id: number }> = {
  readonly key: string;
  readonly album: string;
  readonly artist: string;
  readonly items: readonly T[];
};

export type TagReviewVirtualItem<T extends { id: number }> =
  | {
      readonly kind: 'header';
      readonly key: string;
      readonly groupKey: string;
      readonly groupIndex: number;
      readonly album: string;
      readonly artist: string;
      readonly count: number;
    }
  | {
      readonly kind: 'track';
      readonly key: number;
      readonly groupKey: string;
      readonly groupIndex: number;
      readonly album: string;
      readonly artist: string;
      readonly count: number;
      readonly track: T;
      readonly trackIndex: number;
      readonly isLastInGroup: boolean;
    };

/**
 * Flattens album-grouped Tag Review tracks into a single typed list of album headers and
 * track rows so the virtual list can slice both uniformly while tracking `aria-posinset`
 * (`trackIndex`), group boundary hairlines (`isLastInGroup`), and the active sticky header.
 */
export function flattenTagReviewGroups<T extends { id: number }>(
  groups: readonly AlbumGroupLike<T>[]
): TagReviewVirtualItem<T>[] {
  const flat: TagReviewVirtualItem<T>[] = [];
  let trackIndex = 0;
  for (let gi = 0; gi < groups.length; gi++) {
    const g = groups[gi];
    const count = g.items.length;
    flat.push({
      kind: 'header',
      key: `header:${g.key}`,
      groupKey: g.key,
      groupIndex: gi,
      album: g.album,
      artist: g.artist,
      count
    });
    for (let ti = 0; ti < count; ti++) {
      const track = g.items[ti];
      flat.push({
        kind: 'track',
        key: track.id,
        groupKey: g.key,
        groupIndex: gi,
        album: g.album,
        artist: g.artist,
        count,
        track,
        trackIndex,
        isLastInGroup: ti === count - 1
      });
      trackIndex += 1;
    }
  }
  return flat;
}
