import { describe, expect, it } from 'vitest';
import { formatRelativeTime, formatTotalDuration } from './formatters';

/*
 * formatRelativeTime first rounds the elapsed time to whole seconds, so every integer second is
 * every input it can distinguish. The claim checked: the label never reads as more recent for an
 * older instant. Here exhaustively from 0 to 2 days (every minute and hour boundary); for all
 * integers by Z3 in invariants/formatters/relative_time_monotone.py.
 */

const THEN = '2026-11-01T00:00:00Z';
const THEN_MS = Date.parse(THEN);

function magnitude(label: string): number {
  if (label === 'just now') return 0;
  const m = /^(\d+) min ago$/.exec(label);
  if (m) return Number(m[1]) * 60;
  const h = /^(\d+)h ago$/.exec(label);
  if (h) return Number(h[1]) * 3600;
  const d = /^(\d+)d ago$/.exec(label);
  if (d) return Number(d[1]) * 86_400;
  return Infinity;
}

describe('formatRelativeTime over every whole second from 0 to 2 days', () => {
  it('never shows an older instant as more recent', () => {
    let previous = -1;
    const bad: unknown[] = [];
    for (let secs = 0; secs <= 2 * 86_400; secs++) {
      const label = formatRelativeTime(THEN, THEN_MS + secs * 1000);
      const value = magnitude(label);
      if (value < previous) bad.push({ secs, label });
      previous = value;
    }
    expect(bad, 'label magnitude non-decreasing in elapsed seconds').toEqual([]);
  });
});

describe('formatTotalDuration', () => {
  it('pins every hundredth of a second below a minute that reads "0 sec" or "60 sec"', () => {
    const bad: string[] = [];
    for (let hundredths = 1; hundredths < 6000; hundredths++) {
      const label = formatTotalDuration(hundredths / 100);
      if (label === '60 sec' || label === '0 sec') bad.push(`${hundredths / 100}: ${label}`);
    }
    expect(bad.length, '49 "0 sec" (0.01-0.49) and 50 "60 sec" (59.50-59.99)').toBe(99);
    expect(bad[0]).toBe('0.01: 0 sec');
    expect(bad.at(-1)).toBe('59.99: 60 sec');
  });

  it.fails('never reads "60 sec" or "0 sec" for a positive total under a minute', () => {
    expect([formatTotalDuration(59.6), formatTotalDuration(0.2)]).toEqual(['1 min', '1 sec']);
  });
});
