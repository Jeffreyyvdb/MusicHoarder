import { describe, expect, it } from 'vitest';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import InboxVirtualList from './InboxVirtualList.svelte';
import {
  buildVirtualLayout,
  computeScrollTargetForIndex,
  computeVirtualWindow,
  DEFAULT_OVERSCAN,
  findItemIndexAtOffset,
  FLING_OVERSCAN,
  flattenTagReviewGroups,
  inboxAlbumHeaderHeight,
  inboxRowHeight,
  itemHeightOf,
  itemTopOf,
  type TagReviewVirtualItem
} from './virtual-window';

function makeGroupedFixture(groupCount: number, tracksPerGroup: number) {
  let id = 1;
  return Array.from({ length: groupCount }, (_, gi) => ({
    key: `artist-${gi}::album-${gi}`,
    album: `Album ${gi + 1}`,
    artist: `Artist ${gi + 1}`,
    items: Array.from({ length: tracksPerGroup }, (_, ti) => ({
      id: id++,
      title: `Track ${gi + 1}-${ti + 1}`
    }))
  }));
}

describe('inbox virtual windowing math', () => {
  it('computes fixed row and album header heights from compact mode and Dynamic Type scale', () => {
    expect(inboxRowHeight(false, 1)).toBe(58);
    expect(inboxRowHeight(false, 2)).toBe(58);
    expect(inboxRowHeight(true, 1)).toBe(60);
    expect(inboxRowHeight(true, 0.82)).toBe(60);
    expect(inboxRowHeight(true, 1.5)).toBe(90);
    expect(inboxRowHeight(true, 2)).toBe(120);

    expect(inboxAlbumHeaderHeight(false, 1)).toBe(28);
    expect(inboxAlbumHeaderHeight(true, 1)).toBe(38);
    expect(inboxAlbumHeaderHeight(true, 2)).toBe(56);
  });

  it('keeps mounted window strictly bounded to O(viewport) for a 2,000-track uniform queue', () => {
    const items = Array.from({ length: 2000 }, (_, i) => ({ id: i + 1 }));
    const rowH = inboxRowHeight(false, 1);
    const layout = buildVirtualLayout(items, rowH);

    expect(layout.uniform).toBe(true);
    expect(layout.totalHeight).toBe(2000 * rowH);

    const viewportH = 600;
    for (const scrollTop of [0, 5_000, 50_000, layout.totalHeight - viewportH]) {
      const win = computeVirtualWindow(layout, scrollTop, 0, viewportH, DEFAULT_OVERSCAN);
      const mounted = win.endIndex - win.startIndex;
      expect(mounted).toBeGreaterThan(0);
      expect(mounted).toBeLessThan(40);
      expect(mounted).toBeLessThan(items.length);
    }

    // Fast fling shrinks overscan from DEFAULT_OVERSCAN (8) to FLING_OVERSCAN (2).
    const normalWin = computeVirtualWindow(layout, 20_000, 0, viewportH, DEFAULT_OVERSCAN);
    const flingWin = computeVirtualWindow(layout, 20_000, 0, viewportH, FLING_OVERSCAN);
    expect(flingWin.endIndex - flingWin.startIndex).toBeLessThan(
      normalWin.endIndex - normalWin.startIndex
    );
  });

  it('flattens 2,000 grouped Tag Review tracks and tracks active sticky album headers across scroll', () => {
    const groups = makeGroupedFixture(100, 20);
    const flat = flattenTagReviewGroups(groups);

    // 100 album headers + 2,000 tracks = 2,100 flat items.
    expect(flat).toHaveLength(2100);
    const trackItems = flat.filter((item) => item.kind === 'track');
    expect(trackItems).toHaveLength(2000);
    expect(trackItems[0]?.trackIndex).toBe(0);
    expect(trackItems[0]?.isLastInGroup).toBe(false);
    expect(trackItems[19]?.trackIndex).toBe(19);
    expect(trackItems[19]?.isLastInGroup).toBe(true);
    expect(trackItems[1999]?.trackIndex).toBe(1999);
    expect(trackItems[1999]?.isLastInGroup).toBe(true);

    const headerH = inboxAlbumHeaderHeight(false, 1);
    const rowH = inboxRowHeight(false, 1);
    const layout = buildVirtualLayout(flat, (item) => (item.kind === 'header' ? headerH : rowH));

    expect(layout.uniform).toBe(false);
    expect(layout.totalHeight).toBe(100 * headerH + 2000 * rowH);

    // Scrolling through the list keeps mounted window O(viewport) and identifies the right active album.
    const viewportH = 600;
    for (const groupIdx of [0, 1, 25, 50, 99]) {
      const flatHeaderIdx = groupIdx * 21;
      const offset = itemTopOf(layout, flatHeaderIdx);
      const activeIdx = findItemIndexAtOffset(layout, offset);
      expect(flat[activeIdx]?.groupIndex).toBe(groupIdx);
      expect(flat[activeIdx]?.album).toBe(`Album ${groupIdx + 1}`);

      const win = computeVirtualWindow(layout, offset, 0, viewportH, DEFAULT_OVERSCAN);
      const mounted = win.endIndex - win.startIndex;
      expect(mounted).toBeGreaterThan(0);
      expect(mounted).toBeLessThan(40);
      expect(mounted).toBeLessThan(flat.length);
    }
  });

  it('computes scrollToKey target with sticky inset and alignment modes', () => {
    const groups = makeGroupedFixture(10, 20);
    const flat = flattenTagReviewGroups(groups);
    const headerH = inboxAlbumHeaderHeight(false, 1);
    const rowH = inboxRowHeight(false, 1);
    const layout = buildVirtualLayout(flat, (item) => (item.kind === 'header' ? headerH : rowH));

    // Item already fully visible returns null for nearest alignment.
    expect(computeScrollTargetForIndex(layout, 2, 0, 0, 600, headerH, 'nearest')).toBeNull();

    // Off-screen item below viewport scrolls down so its bottom aligns with viewport bottom.
    const targetIdx = 120;
    const targetDown = computeScrollTargetForIndex(
      layout,
      targetIdx,
      0,
      0,
      600,
      headerH,
      'nearest'
    );
    expect(targetDown).not.toBeNull();
    const expectedBottom = itemTopOf(layout, targetIdx) + itemHeightOf(layout, targetIdx) - 600;
    expect(targetDown).toBe(expectedBottom);

    // Off-screen item above viewport scrolls up so its top clears the sticky header inset.
    const targetUp = computeScrollTargetForIndex(layout, 5, 0, 4000, 600, headerH, 'nearest');
    expect(targetUp).toBe(itemTopOf(layout, 5) - headerH);

    // Center alignment places a deep-linked item in the middle of the available viewport.
    const centered = computeScrollTargetForIndex(layout, 100, 0, 0, 600, headerH, 'center');
    expect(centered).not.toBeNull();
    expect(centered!).toBeGreaterThan(0);
    expect(centered!).toBeLessThan(layout.totalHeight - 600);
  });
});

describe('InboxVirtualList rendered DOM regression (2,000-track fixture)', () => {
  it('mounts strictly fewer rows than total queue length and emits ARIA setsize/posinset and group labels', () => {
    const groups = makeGroupedFixture(100, 20);
    const flat = flattenTagReviewGroups(groups);
    const headerH = inboxAlbumHeaderHeight(false, 1);
    const rowH = inboxRowHeight(false, 1);

    type TestItem = TagReviewVirtualItem<{ id: number; title: string }>;

    const stickyHeader = createRawSnippet<[unknown, number]>((getActive) => ({
      render: () => {
        const active = getActive() as TestItem;
        return `<div data-sticky-album-header="" aria-hidden="true">${active.album}</div>`;
      }
    }));

    const row = createRawSnippet<[unknown, number, number, number]>(
      (getItem, _getIndex, getTop, getHeight) => ({
        render: () => {
          const item = getItem() as TestItem;
          if (item.kind === 'header') {
            return `<div role="group" aria-labelledby="alb-${item.groupIndex}" style="top: ${getTop()}px; height: ${getHeight()}px;"><span id="alb-${item.groupIndex}">${item.album}</span></div>`;
          }
          return `<div role="listitem" data-virtual-row="${item.track.id}" aria-setsize="2000" aria-posinset="${item.trackIndex + 1}" style="top: ${getTop()}px; height: ${getHeight()}px;">${item.track.title}</div>`;
        }
      })
    );

    const { body } = render(InboxVirtualList, {
      props: {
        items: flat,
        getKey: (item: unknown) => (item as TestItem).key,
        itemHeight: (item: unknown) => ((item as TestItem).kind === 'header' ? headerH : rowH),
        scrollEl: null,
        listLabel: 'Tracks awaiting review',
        stickyHeaderHeight: headerH,
        stickyHeader,
        row
      }
    });

    const mountedRows = (body.match(/data-virtual-row="/g) ?? []).length;
    expect(mountedRows).toBeGreaterThan(0);
    expect(mountedRows).toBeLessThan(40);
    expect(mountedRows).toBeLessThan(2000);

    expect(body).toContain('role="list"');
    expect(body).toContain('aria-label="Tracks awaiting review"');
    expect(body).toContain('data-sticky-album-header=""');
    expect(body).toContain('role="group"');
    expect(body).toContain('aria-labelledby="alb-0"');
    expect(body).toContain('aria-setsize="2000"');
    expect(body).toContain('aria-posinset="1"');
    expect(body).toContain(`height: ${100 * headerH + 2000 * rowH}px;`);
  });
});
