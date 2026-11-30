import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { backPreviews } from './back-preview';

/**
 * The preview cache's bound (back-preview.ts:60-63): every capture sequence of length 0-6 over 5
 * distinct path+query keys is replayed against the real cache, which must hold exactly the 4 most
 * recently captured keys. The cache compares keys only for equality and evicts by insertion order,
 * so 5 keys and length 6 reach every eviction shape (an eviction, a refresh before eviction, a
 * refresh of the oldest). That the key drops the hash is checked on its own.
 */

const HREFS = ['/a', '/b', '/c?x=1', '/d', '/e'];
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
    expect(runs).toBe((5 ** 7 - 1) / 4);
    expect(failures.slice(0, 5), `${failures.length} wrong answers`).toEqual([]);
  });

  it('keys a page by path and query, so a hash change hits the same preview', () => {
    const node = fakeNode();
    backPreviews.capture('/c?x=1#top', node);
    expect(backPreviews.get('/c?x=1', node)).not.toBeNull();
    expect(backPreviews.get('/c?x=2', node)).toBeNull();
  });
});
