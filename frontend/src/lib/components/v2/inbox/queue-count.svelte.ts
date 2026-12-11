import { untrack } from 'svelte';

export type QueueCountCallback = (n: number | null) => void;

export type QueueCountOptions = {
  /** True while the queue is performing an initial (non-quiet) load. */
  loading: () => boolean;
  /** Non-empty error message when the queue's initial load failed. */
  error: () => string | null | undefined;
  /** Current number of items in the queue. */
  count: () => number;
  /**
   * Getter returning the optional `oncount` prop callback. Read and invoked inside `untrack()` so
   * parent callback identity changes (or reactive reads inside the callback) do not re-trigger the
   * effect and cause `effect_update_depth_exceeded` loops.
   */
  oncount?: () => QueueCountCallback | undefined;
};

/**
 * Publishes an Inbox queue's live item count to its parent (and through `InboxV2` to
 * `nav-badges.svelte.ts`).
 *
 * Emits `null` while `loading()` is true or `error()` is truthy so `publishInboxQueueCount`
 * preserves the last known server/store badge totals instead of resetting them to `0` on transient
 * load failures. Once loaded without error, emits `count()` (including `0` for genuinely empty
 * queues).
 *
 * Call during component initialisation: it registers an `$effect`.
 */
export function publishQueueCount(opts: QueueCountOptions): void {
  $effect(() => {
    const n = opts.loading() || opts.error() ? null : opts.count();
    untrack(() => opts.oncount?.()?.(n));
  });
}
