import { describe, expect, it } from 'vitest';
import { captureTopVisibleLine, computeAnchoredScrollTop } from './scroll-anchor.ts';

function fakeContainer(opts: {
  containerTop: number;
  scrollTop: number;
  lines: { index: number; top: number; bottom: number }[];
}) {
  const elements = opts.lines.map((line) => ({
    dataset: { lyricLine: String(line.index) },
    getBoundingClientRect: () => ({ top: line.top, bottom: line.bottom })
  }));
  return {
    scrollTop: opts.scrollTop,
    getBoundingClientRect: () => ({ top: opts.containerTop }),
    querySelectorAll: () => elements,
    querySelector: (selector: string) => {
      const match = /\[data-lyric-line="(\d+)"\]/.exec(selector);
      if (!match) return null;
      const idx = Number(match[1]);
      return elements.find((el) => el.dataset.lyricLine === String(idx)) ?? null;
    }
  };
}

describe('scroll-anchor', () => {
  it('captures the first lyric line whose bottom is below the container top', () => {
    const container = fakeContainer({
      containerTop: 100,
      scrollTop: 320,
      lines: [
        { index: 0, top: 20, bottom: 60 },
        { index: 1, top: 60, bottom: 100 }, // flush with top, not visible
        { index: 2, top: 100, bottom: 140 }, // top visible
        { index: 3, top: 140, bottom: 180 }
      ]
    });

    expect(captureTopVisibleLine(container)).toEqual({ index: 2, offset: 0 });
  });

  it('captures a partially scrolled-off top line with its negative viewport offset', () => {
    const container = fakeContainer({
      containerTop: 100,
      scrollTop: 350,
      lines: [
        { index: 4, top: 85, bottom: 125 }, // partially visible
        { index: 5, top: 125, bottom: 165 }
      ]
    });

    expect(captureTopVisibleLine(container)).toEqual({ index: 4, offset: -15 });
  });

  it('computes the adjusted scrollTop when secondary lines push the anchored line downward', () => {
    const anchor = { index: 5, offset: 20 };
    const afterExpand = fakeContainer({
      containerTop: 100,
      scrollTop: 500,
      lines: [{ index: 5, top: 320, bottom: 380 }] // shifted down by +200px
    });

    expect(computeAnchoredScrollTop(afterExpand, anchor)).toBe(700);
  });

  it('computes the adjusted scrollTop when hiding secondary lines pulls the anchored line upward', () => {
    const anchor = { index: 5, offset: 20 };
    const afterCollapse = fakeContainer({
      containerTop: 100,
      scrollTop: 700,
      lines: [{ index: 5, top: -80, bottom: -40 }] // shifted up by -200px
    });

    expect(computeAnchoredScrollTop(afterCollapse, anchor)).toBe(500);
  });

  it('clamps adjusted scrollTop at 0 and returns null when drift is sub-pixel', () => {
    const clamped = fakeContainer({
      containerTop: 100,
      scrollTop: 40,
      lines: [{ index: 1, top: 20, bottom: 60 }] // offset -80 vs +20 -> delta -100
    });
    expect(computeAnchoredScrollTop(clamped, { index: 1, offset: 20 })).toBe(0);

    const stable = fakeContainer({
      containerTop: 100,
      scrollTop: 200,
      lines: [{ index: 1, top: 120.2, bottom: 160.2 }]
    });
    expect(computeAnchoredScrollTop(stable, { index: 1, offset: 20 })).toBeNull();
  });
});
