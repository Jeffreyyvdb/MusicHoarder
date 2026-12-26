<script lang="ts" generics="T">
  import type { Snippet } from 'svelte';
  import { attachVelocityTracker, FLING_VELOCITY_PX_S } from '#lib/viewport-fill.ts';
  import { cn } from '#lib/utils.ts';
  import {
    buildVirtualLayout,
    computeScrollTargetForIndex,
    computeVirtualWindow,
    DEFAULT_OVERSCAN,
    findItemIndexAtOffset,
    FLING_OVERSCAN,
    itemHeightOf,
    itemTopOf,
    type ScrollAlign
  } from './virtual-window';

  type Props = {
    items: readonly T[];
    getKey: (item: T) => string | number;
    itemHeight: number | ((item: T) => number);
    /** The ScrollArea viewport element that scrolls this list. */
    scrollEl: HTMLElement | null;
    /** Accessible label for the virtualized `role="list"` container. */
    listLabel: string;
    /** Height of the sticky header (if any) pinned at the top of the spacer. */
    stickyHeaderHeight?: number;
    /** Optional sticky header rendered above the spacer, given the active item at the top edge. */
    stickyHeader?: Snippet<[activeItem: T, activeIndex: number]>;
    /** Renders one mounted item at its exact `(top, height)` slot inside the spacer. */
    row: Snippet<[item: T, index: number, top: number, height: number]>;
    class?: string;
  };

  const {
    items,
    getKey,
    itemHeight,
    scrollEl,
    listLabel,
    stickyHeaderHeight = 0,
    stickyHeader,
    row,
    class: className
  }: Props = $props();

  let rowsEl = $state<HTMLDivElement>();
  let scrollTop = $state(0);
  let scrollVelocity = $state(0);
  let viewportH = $state(600);
  let headerH = $state(0);
  let navbarH = $state(0);

  const layout = $derived(buildVirtualLayout(items, itemHeight));
  const keyToIndex = $derived.by(() => {
    const map = new Map<string | number, number>();
    for (let i = 0; i < items.length; i++) {
      map.set(getKey(items[i]), i);
    }
    return map;
  });

  const overscan = $derived(
    scrollVelocity > FLING_VELOCITY_PX_S ? FLING_OVERSCAN : DEFAULT_OVERSCAN
  );
  const windowRange = $derived(
    computeVirtualWindow(layout, scrollTop, headerH, viewportH, overscan)
  );
  const visible = $derived(items.slice(windowRange.startIndex, windowRange.endIndex));

  const activeOffset = $derived(Math.max(0, scrollTop + navbarH - headerH));
  const activeIndex = $derived(findItemIndexAtOffset(layout, activeOffset));
  const activeItem = $derived(activeIndex >= 0 ? items[activeIndex] : undefined);

  $effect(() => {
    const el = scrollEl;
    if (!el) return;
    scrollTop = el.scrollTop;
    const tracker = attachVelocityTracker(el);
    // Re-read velocity once scrolling settles so a fast fling that stops dead restores full overscan.
    let settle: ReturnType<typeof setTimeout> | undefined;
    const onScroll = () => {
      scrollTop = el.scrollTop;
      scrollVelocity = tracker.velocity();
      clearTimeout(settle);
      settle = setTimeout(() => (scrollVelocity = tracker.velocity()), 150);
    };
    el.addEventListener('scroll', onScroll, { passive: true });
    return () => {
      el.removeEventListener('scroll', onScroll);
      clearTimeout(settle);
      tracker.destroy();
    };
  });

  // Measure viewport height, spacer offset, and sticky navbar height inside ResizeObserver's
  // post-layout callback (never synchronously on mount, matching TrackList.svelte).
  $effect(() => {
    const el = scrollEl;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const content = el.firstElementChild ?? el;
    const measure = () => {
      viewportH = el.clientHeight || 600;
      if (rowsEl) {
        const elRect = el.getBoundingClientRect();
        const rowsRect = rowsEl.getBoundingClientRect();
        headerH = Math.max(0, rowsRect.top - elRect.top + el.scrollTop);
      } else {
        headerH = 0;
      }
      const rawNav = parseFloat(getComputedStyle(el).getPropertyValue('--mh-navbar-h'));
      navbarH = Number.isFinite(rawNav) && rawNav > 0 ? rawNav : 0;
    };
    const ro = new ResizeObserver(measure);
    const observeAll = () => {
      ro.disconnect();
      ro.observe(el);
      if (rowsEl) ro.observe(rowsEl);
      for (const child of content.children) ro.observe(child);
    };
    const mo = new MutationObserver(observeAll);
    observeAll();
    mo.observe(content, { childList: true });
    return () => {
      ro.disconnect();
      mo.disconnect();
    };
  });

  /**
   * Brings the item identified by `key` into the viewport and synchronously updates the virtual
   * window so its DOM node mounts on the immediate Svelte tick (for keyboard navigation,
   * deep links, and `QueueFocus.restore()`).
   */
  export function scrollToKey(key: string | number, opts?: { align?: ScrollAlign }): boolean {
    const index = keyToIndex.get(key);
    if (index == null) return false;

    const el = scrollEl;
    const current = el ? el.scrollTop : scrollTop;
    const target = computeScrollTargetForIndex(
      layout,
      index,
      headerH,
      current,
      viewportH,
      navbarH + stickyHeaderHeight,
      opts?.align ?? 'nearest'
    );

    if (target != null) {
      if (el) el.scrollTop = target;
      scrollTop = target;
    } else if (el && scrollTop !== el.scrollTop) {
      scrollTop = el.scrollTop;
    }
    return true;
  }
</script>

{#if stickyHeader && activeItem !== undefined}
  {@render stickyHeader(activeItem, activeIndex)}
{/if}

<div
  bind:this={rowsEl}
  role="list"
  aria-label={listLabel}
  class={cn('relative', className)}
  style="height: {layout.totalHeight}px;"
>
  {#each visible as item, vi (getKey(item))}
    {@const index = windowRange.startIndex + vi}
    {@const top = itemTopOf(layout, index)}
    {@const height = itemHeightOf(layout, index)}
    {@render row(item, index, top, height)}
  {/each}
</div>
