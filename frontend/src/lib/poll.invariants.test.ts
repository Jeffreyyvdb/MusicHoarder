import { afterEach, describe, expect, it, vi } from 'vitest';
import { poll } from './poll';

/**
 * Every event sequence up to depth 6 over hide / show / a repeated visible event / one interval
 * elapsing / stop, from both starting visibilities, with and without `immediate`: 4 × 5^6 runs of
 * the real poll(). Its closure state is (timer set?, stopped?) and the page's visibility, 8
 * combinations; depth 6 reaches each from both starts and takes every event from each.
 */

type Visibility = 'visible' | 'hidden';
type Event = 'hide' | 'show' | 'again' | 'tick' | 'stop';
const EVENTS: Event[] = ['hide', 'show', 'again', 'tick', 'stop'];
const INTERVAL = 1000;
const DEPTH = 6;

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function* sequences(depth: number): Generator<Event[]> {
  if (depth === 0) {
    yield [];
    return;
  }
  for (const head of sequences(depth - 1)) for (const e of EVENTS) yield [...head, e];
}

/** Runs one sequence; returns the first violated property, or null. */
function run(
  start: Visibility,
  immediate: boolean,
  events: Event[],
  brokenCatchUp = false
): string | null {
  const doc = Object.assign(new EventTarget(), { visibilityState: start as Visibility });
  vi.stubGlobal('document', doc);
  let calls = 0;
  const stop = poll(() => calls++, INTERVAL, { immediate });
  if (calls !== (immediate ? 1 : 0)) return `start made ${calls} calls`;
  let stopped = false;
  for (const e of events) {
    const before = calls;
    const wasHidden = doc.visibilityState === 'hidden';
    if (e === 'stop') {
      stop();
      stopped = true;
    } else if (e === 'tick') {
      vi.advanceTimersByTime(INTERVAL);
    } else {
      doc.visibilityState = e === 'hide' ? 'hidden' : 'visible';
      doc.dispatchEvent(new globalThis.Event('visibilitychange'));
      if (brokenCatchUp && e === 'again') calls++;
    }
    const made = calls - before;
    let expected: number;
    if (stopped || e === 'hide' || e === 'stop') expected = 0;
    else if (e === 'tick') expected = doc.visibilityState === 'hidden' ? 0 : 1;
    else expected = wasHidden ? 1 : 0;
    if (made !== expected)
      return `${e} after [${events.join(',')}] made ${made} calls, expected ${expected}`;
  }
  return null;
}

describe('poll(), every event sequence to depth 6', () => {
  it('calls once per interval only while visible, catches up exactly once per show, and never after stop', () => {
    vi.useFakeTimers();
    const failures: string[] = [];
    let runs = 0;
    for (const start of ['visible', 'hidden'] as const)
      for (const immediate of [false, true])
        for (const events of sequences(DEPTH)) {
          runs++;
          vi.clearAllTimers();
          const failure = run(start, immediate, events);
          if (failure) failures.push(`${start}/${immediate}: ${failure}`);
        }
    expect(runs).toBe(4 * 5 ** DEPTH);
    expect(failures.slice(0, 5), `${failures.length} violating sequences`).toEqual([]);
  });

  it('notices a poll that calls on a repeated visible event (mutation)', () => {
    vi.useFakeTimers();
    expect(run('visible', false, ['again'], true)).toMatch(/again .* made 1 calls, expected 0/);
  });
});
