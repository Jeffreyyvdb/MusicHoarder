import { createSubscriber } from 'svelte/reactivity';

/**
 * Per-key reactive slot holding a single tile's built flag.
 *
 * A plain `Map<string, BuildSlot>` (rather than `SvelteSet` or `$state.raw(Set)`) ensures that
 * reading `isBuilt(key)` subscribes ONLY to that key's signal. `SvelteSet.has` reads a shared
 * `#version` signal for absent keys, which still fans out O(N) notifications on every scroll batch;
 * per-key slots keep each `markBuilt(batch)` strictly O(k) with zero collection cloning.
 *
 * Uses `createSubscriber` rather than lazily constructing `$state` inside `isBuilt`, because
 * Svelte 5 treats `$state` created during an active reaction as local to that reaction and skips
 * subscribing to it. Once a slot is built (`#built === true`), it never reverts while in the list,
 * so `built` returns `true` directly without keeping an active subscription.
 */
class BuildSlot {
  #built: boolean;
  #update: (() => void) | undefined;
  #subscribe: () => void;

  constructor(initial = false) {
    this.#built = initial;
    this.#subscribe = createSubscriber((update) => {
      this.#update = update;
      return () => {
        this.#update = undefined;
      };
    });
  }

  get built(): boolean {
    if (this.#built) return true;
    this.#subscribe();
    return this.#built;
  }

  peek(): boolean {
    return this.#built;
  }

  mark(): void {
    if (this.#built) return;
    this.#built = true;
    this.#update?.();
  }
}

export type ViewportBuildState = {
  /** Reactive check: subscribes only to `key`'s slot so other tiles never re-run. */
  isBuilt: (key: string) => boolean;
  /** Non-reactive check for watchers/effects (never subscribes or allocates a slot). */
  peekBuilt: (key: string) => boolean;
  /** Marks `keys` built in O(k) without cloning any collection. */
  markBuilt: (keys: Iterable<string>) => void;
  /**
   * Reconciles built state with the current list: preserves surviving keys (both built and unbuilt
   * so mounted tiles keep their slot subscriptions), marks the first `firstScreen` items built,
   * and deletes keys that left the list so memory stays bounded.
   */
  sync: {
    (items: readonly { readonly key: string }[], firstScreen: number): void;
    <T>(items: readonly T[], firstScreen: number, keyOf: (item: T) => string): void;
  };
  /** Number of currently tracked key slots. */
  readonly size: number;
};

const defaultKeyOf = (item: { readonly key: string }): string => item.key;

/**
 * Creates a per-key reactive build state for {@link watchNearViewport} callers.
 */
export function createViewportBuildState(): ViewportBuildState {
  const slots = new Map<string, BuildSlot>();

  function isBuilt(key: string): boolean {
    let slot = slots.get(key);
    if (!slot) {
      slot = new BuildSlot(false);
      slots.set(key, slot);
    }
    return slot.built;
  }

  function peekBuilt(key: string): boolean {
    return slots.get(key)?.peek() ?? false;
  }

  function markBuilt(keys: Iterable<string>): void {
    for (const key of keys) {
      const slot = slots.get(key);
      if (slot) {
        slot.mark();
      } else {
        slots.set(key, new BuildSlot(true));
      }
    }
  }

  function sync(items: readonly { readonly key: string }[], firstScreen: number): void;
  function sync<T>(items: readonly T[], firstScreen: number, keyOf: (item: T) => string): void;
  function sync<T>(
    items: readonly T[],
    firstScreen: number,
    keyOf: (item: T) => string = defaultKeyOf as (item: T) => string
  ): void {
    if (items.length === 0) {
      slots.clear();
      return;
    }

    const present = new Set<string>();
    for (let i = 0; i < items.length; i++) {
      const key = keyOf(items[i]);
      present.add(key);
      if (i < firstScreen) {
        const slot = slots.get(key);
        if (slot) {
          slot.mark();
        } else {
          slots.set(key, new BuildSlot(true));
        }
      }
    }

    for (const key of slots.keys()) {
      if (!present.has(key)) {
        slots.delete(key);
      }
    }
  }

  return {
    isBuilt,
    peekBuilt,
    markBuilt,
    sync,
    get size() {
      return slots.size;
    }
  };
}
