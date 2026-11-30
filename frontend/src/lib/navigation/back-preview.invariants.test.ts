import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { backPreviews } from './back-preview';

/**
 * The preview cache's bound (back-preview.ts:60-63): every capture sequence of length 0-6 over 6
 * hrefs (two of which differ only by their hash, which the key drops) is replayed against the real
 * cache, which must hold exactly the 4 most recently captured distinct path+query keys. The cache
 * compares keys only for equality and evicts by insertion order, so 6 hrefs and length 6 reach
 * every eviction shape (an eviction, a refresh before eviction, a refresh of the oldest).
 */

const HREFS = ['/a', '/a#x', '/b', '/c?x=1', '/d', '/e'];
const keyOf = (href: string) => {
  const url = new URL(href, 'https://musichoarder.test');
  return url.pathname + url.search;
};

function fakeNode() {
  const el = {
    removeAttribute: () => {},
    setAttribute: () => {},
    querySelectorAll: () => [],
    style: {},
    inert: false
  };
  return {
    cloneNode: () => el,
    querySelectorAll: () => [],
    clientWidth: 400,
    parentElement: {},
    scrollTop: 0,
    scrollLeft: 0
  } as unknown as HTMLElement;
}

beforeEach(() => {
  vi.stubGlobal('document', { documentElement: { className: '', dataset: {} } });
  vi.stubGlobal('location', { href: 'https://musichoarder.test/overview' });
  vi.stubGlobal('getComputedStyle', () => ({ backgroundColor: '' }));
});

afterEach(() => {
  backPreviews.clear();
  vi.unstubAllGlobals();
});

function* sequences(depth: number): Generator<string[]> {
  if (depth === 0) {
    yield [];
    return;
  }
  for (const head of sequences(depth - 1)) {
    yield* head.length === depth - 1 ? HREFS.map((h) => [...head, h]) : [];
  }
}

describe('backPreviews, every capture sequence to length 6', () => {
  it('keeps exactly the 4 most recently captured pages', () => {
    const node = fakeNode();
    const failures: string[] = [];
    let runs = 0;
    for (let length = 0; length <= 6; length++) {
      for (const seq of sequences(length)) {
        runs++;
        backPreviews.clear();
        const recent: string[] = [];
        for (const href of seq) {
          backPreviews.capture(href, node);
          const k = keyOf(href);
          const at = recent.indexOf(k);
          if (at >= 0) recent.splice(at, 1);
          recent.push(k);
          if (recent.length > 4) recent.shift();
        }
        for (const href of HREFS) {
          const held = backPreviews.get(href, node) !== null;
          if (held !== recent.includes(keyOf(href)))
            failures.push(`[${seq.join(' ')}] ${href}: held=${held}`);
        }
      }
    }
    expect(runs).toBe((6 ** 7 - 1) / 5);
    expect(failures.slice(0, 5), `${failures.length} wrong answers`).toEqual([]);
  });
});
