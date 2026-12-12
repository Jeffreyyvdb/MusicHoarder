import { flushSync } from 'svelte';
import { describe, expect, it } from 'vitest';
import { createViewportBuildState } from './viewport-fill.svelte';

describe('createViewportBuildState', () => {
  it('notifies only the k matching tile subscribers when marking k keys built', () => {
    const N = 200;
    const FIRST_FILL = 12;
    const items = Array.from({ length: N }, (_, i) => ({ key: `tile-${i}` }));
    const state = createViewportBuildState();
    state.sync(items, FIRST_FILL);

    const runCounts = Array.from({ length: N }, () => 0);
    const observed = Array.from({ length: N }, () => false);

    const cleanup = $effect.root(() => {
      for (let i = 0; i < N; i++) {
        const key = items[i].key;
        $effect(() => {
          observed[i] = state.isBuilt(key);
          runCounts[i]++;
        });
      }
    });

    try {
      flushSync();

      // Every tile subscriber ran once on initial mount; only FIRST_FILL are built.
      expect(runCounts.every((count) => count === 1)).toBe(true);
      expect(observed.slice(0, FIRST_FILL).every(Boolean)).toBe(true);
      expect(observed.slice(FIRST_FILL).every((v) => !v)).toBe(true);

      // Mark a batch of k = 8 unbuilt tiles as built.
      const batchIndices = [20, 21, 22, 23, 24, 25, 26, 27];
      state.markBuilt(batchIndices.map((i) => items[i].key));
      flushSync();

      let totalReRuns = 0;
      for (let i = 0; i < N; i++) {
        const expectedRuns = batchIndices.includes(i) ? 2 : 1;
        expect(runCounts[i]).toBe(expectedRuns);
        if (runCounts[i] > 1) totalReRuns += runCounts[i] - 1;
      }
      expect(totalReRuns).toBe(batchIndices.length);
      for (const i of batchIndices) expect(observed[i]).toBe(true);

      // Marking already-built keys again notifies nobody.
      state.markBuilt(batchIndices.map((i) => items[i].key));
      flushSync();
      for (let i = 0; i < N; i++) {
        const expectedRuns = batchIndices.includes(i) ? 2 : 1;
        expect(runCounts[i]).toBe(expectedRuns);
      }
    } finally {
      cleanup();
    }
  });

  it('preserves surviving keys on sync, marks firstScreen built, and deletes removed keys', () => {
    const state = createViewportBuildState();
    const list = (...keys: string[]) => keys.map((key) => ({ key }));

    // Initial seed: first 2 built, remaining unbuilt.
    state.sync(list('a', 'b', 'c', 'd', 'e'), 2);
    expect(state.peekBuilt('a')).toBe(true);
    expect(state.peekBuilt('b')).toBe(true);
    expect(state.peekBuilt('c')).toBe(false);
    expect(state.size).toBe(2);

    // Scroll builds 'd'; subscribe to unbuilt 'c'.
    state.markBuilt(['d']);
    let cRuns = 0;
    let cBuilt = false;
    const cleanup = $effect.root(() => {
      $effect(() => {
        cBuilt = state.isBuilt('c');
        cRuns++;
      });
    });

    try {
      flushSync();
      expect(cBuilt).toBe(false);
      expect(cRuns).toBe(1);
      expect(state.size).toBe(4); // a, b, d, c

      // Re-sort keeps all surviving keys and their slot subscriptions intact.
      state.sync(list('e', 'd', 'c', 'b', 'a'), 1);
      flushSync();
      expect(state.peekBuilt('e')).toBe(true);
      expect(state.peekBuilt('d')).toBe(true);
      expect(state.peekBuilt('b')).toBe(true);
      expect(state.peekBuilt('a')).toBe(true);
      expect(cBuilt).toBe(false);
      expect(cRuns).toBe(1);

      // Marking 'c' built after re-sort still notifies the surviving subscriber.
      state.markBuilt(['c']);
      flushSync();
      expect(cBuilt).toBe(true);
      expect(cRuns).toBe(2);

      // Filtering narrows the list and deletes removed keys so memory stays bounded.
      state.sync(list('b', 'x'), 0);
      expect(state.size).toBe(1);
      expect(state.peekBuilt('b')).toBe(true);
      expect(state.peekBuilt('a')).toBe(false);
      expect(state.peekBuilt('d')).toBe(false);

      // Clearing the filter restores removed keys as unbuilt (except firstScreen).
      state.sync(list('a', 'b', 'c', 'd', 'e'), 1);
      expect(state.peekBuilt('a')).toBe(true);
      expect(state.peekBuilt('b')).toBe(true);
      expect(state.peekBuilt('c')).toBe(false);
      expect(state.peekBuilt('d')).toBe(false);
      expect(state.peekBuilt('e')).toBe(false);

      // Emptying the list clears every tracked slot.
      state.sync([], 36);
      expect(state.size).toBe(0);
    } finally {
      cleanup();
    }
  });

  it('supports a custom keyOf selector and keeps peekBuilt non-reactive', () => {
    const state = createViewportBuildState();
    const byId = (...ids: string[]) => ids.map((id) => ({ id }));
    const keyOf = (item: { readonly id: string }) => item.id;

    state.sync(byId('p1', 'a1', 'ar1', 'a2'), 2, keyOf);
    expect(state.peekBuilt('p1')).toBe(true);
    expect(state.peekBuilt('a1')).toBe(true);
    expect(state.peekBuilt('ar1')).toBe(false);
    // peekBuilt must not allocate a slot for absent keys.
    expect(state.size).toBe(2);

    let peekRuns = 0;
    const cleanup = $effect.root(() => {
      $effect(() => {
        void state.peekBuilt('a1');
        void state.peekBuilt('a2');
        peekRuns++;
      });
    });

    try {
      flushSync();
      expect(peekRuns).toBe(1);

      state.markBuilt(['a2']);
      flushSync();
      // peekBuilt is untracked, so marking 'a2' built does not re-run the effect.
      expect(peekRuns).toBe(1);
      expect(state.peekBuilt('a2')).toBe(true);
    } finally {
      cleanup();
    }
  });

  it('works inside $derived (as compiled from {@const built = buildState.isBuilt(key)}) with O(k) updates', () => {
    const state = createViewportBuildState();
    const items = Array.from({ length: 50 }, (_, i) => ({ key: `k-${i}` }));
    state.sync(items, 5);

    const derivedRuns = Array.from({ length: 50 }, () => 0);
    const results = Array.from({ length: 50 }, () => false);

    const cleanup = $effect.root(() => {
      for (let i = 0; i < 50; i++) {
        const key = items[i].key;
        const built = $derived.by(() => {
          derivedRuns[i]++;
          return state.isBuilt(key);
        });
        $effect(() => {
          results[i] = built;
        });
      }
    });

    try {
      flushSync();
      expect(derivedRuns.every((n) => n === 1)).toBe(true);
      expect(results.slice(0, 5).every(Boolean)).toBe(true);
      expect(results.slice(5).every((v) => !v)).toBe(true);

      state.markBuilt(['k-10', 'k-25', 'k-49']);
      flushSync();

      for (let i = 0; i < 50; i++) {
        const hit = i === 10 || i === 25 || i === 49;
        expect(derivedRuns[i]).toBe(hit ? 2 : 1);
        expect(results[i]).toBe(i < 5 || hit);
      }
    } finally {
      cleanup();
    }
  });
});
