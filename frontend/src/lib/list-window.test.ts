import { describe, expect, it } from 'vitest';
import { windowOf, type ListGeometry } from './list-window.ts';

const list: ListGeometry = { columns: 1, pitch: 72, gap: 0 };
const grid: ListGeometry = { columns: 2, pitch: 240, gap: 20 };

/** Height of everything after the pinned lines, spacers and mounted lines together. */
function totalHeight(count: number, pinned: number, g: ListGeometry, top: number) {
  const w = windowOf(count, pinned, g, top, 800);
  const blocks = [w.before, Math.ceil((w.end - w.start) / g.columns) * g.pitch - g.gap, w.after];
  const shown = blocks.filter((h) => h > 0);
  return shown.reduce((sum, h) => sum + h, 0) + (shown.length - 1) * g.gap;
}

describe('windowOf', () => {
  it('mounts a bounded run whatever the size of the library', () => {
    for (const top of [-300, 0, 50_000, 250_000]) {
      const w = windowOf(3600, 2, list, top, 800);
      expect(w.end - w.start).toBeLessThan(70);
    }
  });

  it('covers the visible lines with room to spare at every position', () => {
    for (const g of [list, grid])
      for (let top = 0; top < 100_000; top += 997) {
        const w = windowOf(3600, 2, g, top, 800);
        const firstVisible = Math.floor(top / g.pitch) * g.columns;
        const lastVisible = Math.ceil((top + 800) / g.pitch) * g.columns;
        expect(w.start).toBeLessThanOrEqual(Math.max(0, firstVisible - g.columns));
        expect(w.end).toBeGreaterThanOrEqual(Math.min(3600, lastVisible + g.columns));
      }
  });

  it('keeps the total height the same at every position', () => {
    for (const g of [list, grid]) {
      const lines = Math.ceil(3601 / g.columns);
      for (const top of [-200, 0, 5000, 60_000, 10_000_000])
        expect(totalHeight(3601, 2, g, top)).toBe(lines * g.pitch - g.gap);
    }
  });

  it('keeps the items that share a line with the pinned ones out of the moving run', () => {
    expect(windowOf(500, 1, grid, 50_000, 800).head).toBe(1);
    expect(windowOf(500, 2, grid, 50_000, 800).head).toBe(0);
    expect(windowOf(500, 1, { ...grid, columns: 3 }, 0, 800)).toMatchObject({ head: 2, start: 2 });
  });

  it('stays inside a list that is shorter than the scroll position', () => {
    expect(windowOf(7, 2, list, 90_000, 800)).toMatchObject({ end: 7, after: 0 });
    expect(windowOf(0, 0, list, 0, 800)).toEqual({
      head: 0,
      start: 0,
      end: 0,
      before: 0,
      after: 0
    });
  });

  it('keeps total height constant and covers visible rows when pinned shares a row (head > 0)', () => {
    for (const [columns, pinned] of [
      [2, 1],
      [3, 1],
      [3, 2],
      [4, 1]
    ]) {
      const g: ListGeometry = { columns, pitch: 240, gap: 20 };
      const head = (columns - (pinned % columns)) % columns;
      const lines = Math.ceil((501 - head) / columns);
      for (const top of [-200, 0, 1200, 30_000]) {
        expect(totalHeight(501, pinned, g, top)).toBe(lines * g.pitch - g.gap);
      }
      // When count <= head, every item sits in the pinned row and nothing is in the moving run.
      expect(windowOf(head, pinned, g, 0, 800)).toEqual({
        head,
        start: head,
        end: head,
        before: 0,
        after: 0
      });
    }
  });

  it('guards against degenerate or zero-sized geometry without returning NaN', () => {
    expect(windowOf(100, 1, { columns: 2, pitch: 0, gap: 20 }, 0, 0)).toEqual({
      head: 0,
      start: 0,
      end: 0,
      before: 0,
      after: 0
    });
    expect(windowOf(100, 1, { columns: 0, pitch: 72, gap: 0 }, 0, 800)).toEqual({
      head: 0,
      start: 0,
      end: 0,
      before: 0,
      after: 0
    });
    const zeroHeight = windowOf(100, 1, grid, 0, 0);
    expect(Number.isNaN(zeroHeight.start)).toBe(false);
    expect(Number.isNaN(zeroHeight.end)).toBe(false);
    // Degenerate gap > pitch never produces negative spacer heights.
    const tight = windowOf(500, 0, { columns: 2, pitch: 10, gap: 20 }, 2000, 800);
    expect(tight.before).toBeGreaterThanOrEqual(0);
    expect(tight.after).toBeGreaterThanOrEqual(0);
  });
});
