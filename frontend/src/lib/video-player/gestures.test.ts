import { describe, expect, it } from 'vitest';
import {
  ARROW_BURST_CAP_S,
  ARROW_SKIP_S,
  BURST_WINDOW_MS,
  DOUBLE_TAP_MS,
  TAP_SKIP_S,
  classifyTap,
  createSkipBurst,
  tapZone
} from './gestures.ts';

describe('arrow-key skip bursts', () => {
  const arrows = () => createSkipBurst({ step: ARROW_SKIP_S, cap: ARROW_BURST_CAP_S });

  it('skips 5s per press and adds quick presses up to 15s', () => {
    const burst = arrows();
    expect(burst.press(1, 0)).toEqual({ by: 5, total: 5 });
    expect(burst.press(1, 100)).toEqual({ by: 5, total: 10 });
    expect(burst.press(1, 200)).toEqual({ by: 5, total: 15 });
    expect(burst.press(1, 300)).toEqual({ by: 0, total: 15 });
  });

  it('starts over after a pause', () => {
    const burst = arrows();
    burst.press(1, 0);
    burst.press(1, 100);
    burst.press(1, 200);
    expect(burst.press(1, 200 + BURST_WINDOW_MS + 1)).toEqual({ by: 5, total: 5 });
  });

  it('starts over when the direction changes', () => {
    const burst = arrows();
    burst.press(1, 0);
    burst.press(1, 100);
    expect(burst.press(-1, 200)).toEqual({ by: -5, total: -5 });
  });
});

describe('double-tap skips', () => {
  it('add 10s per tap with no cap', () => {
    const burst = createSkipBurst({ step: TAP_SKIP_S });
    burst.press(-1, 0);
    burst.press(-1, 300);
    expect(burst.press(-1, 600)).toEqual({ by: -10, total: -30 });
  });
});

describe('tapZone', () => {
  it('splits the picture in thirds', () => {
    expect(tapZone(10, 300)).toBe('left');
    expect(tapZone(150, 300)).toBe('center');
    expect(tapZone(290, 300)).toBe('right');
  });
});

describe('classifyTap', () => {
  it('shows or hides the controls on a single tap, never pauses', () => {
    expect(classifyTap({ zone: 'center', now: 0, lastTap: null, burstDirection: null })).toEqual({
      kind: 'toggle-controls'
    });
    expect(classifyTap({ zone: 'left', now: 0, lastTap: null, burstDirection: null })).toEqual({
      kind: 'toggle-controls'
    });
  });

  it('skips on a double tap on a side', () => {
    const lastTap = { at: 0, zone: 'right' as const };
    expect(
      classifyTap({ zone: 'right', now: DOUBLE_TAP_MS, lastTap, burstDirection: null })
    ).toEqual({
      kind: 'skip',
      direction: 1
    });
  });

  it('keeps skipping on single taps while a side burst is open on the same side', () => {
    expect(classifyTap({ zone: 'left', now: 5000, lastTap: null, burstDirection: -1 })).toEqual({
      kind: 'skip',
      direction: -1
    });
  });

  it('does not continue a burst on the opposite side with a single tap', () => {
    expect(
      classifyTap({
        zone: 'left',
        now: 450,
        lastTap: { at: 100, zone: 'right' },
        burstDirection: 1
      })
    ).toEqual({ kind: 'toggle-controls' });
    // A double tap on the opposite side still skips in that direction.
    expect(
      classifyTap({
        zone: 'left',
        now: 600,
        lastTap: { at: 450, zone: 'left' },
        burstDirection: 1
      })
    ).toEqual({ kind: 'skip', direction: -1 });
  });

  it('goes fullscreen on a double tap in the middle', () => {
    const lastTap = { at: 0, zone: 'center' as const };
    expect(classifyTap({ zone: 'center', now: 100, lastTap, burstDirection: 1 })).toEqual({
      kind: 'fullscreen'
    });
  });

  it('treats two slow taps, or taps in different zones, as two single taps', () => {
    expect(
      classifyTap({
        zone: 'right',
        now: DOUBLE_TAP_MS + 1,
        lastTap: { at: 0, zone: 'right' },
        burstDirection: null
      })
    ).toEqual({ kind: 'toggle-controls' });
    expect(
      classifyTap({
        zone: 'right',
        now: 100,
        lastTap: { at: 0, zone: 'left' },
        burstDirection: null
      })
    ).toEqual({ kind: 'toggle-controls' });
  });
});
