import { untrack } from 'svelte';
import { toast } from 'svelte-sonner';
import { QueueFocus } from '#lib/hooks/queue-focus.svelte.ts';

export type DedupQueueActionError = {
  key: string;
  message: string;
};

export type DedupQueueFocusOptions = {
  force?: boolean;
  index?: number;
};

export type DedupQueueOptions = {
  /** Loads the queue's backing data and updates caller-owned state. */
  fetch: () => Promise<void>;
  /** Total remaining items in the queue (drives `oncount` and empty-state detection). */
  total: () => number;
  /** Optional callback reporting the current queue count (`null` while loading). */
  oncount?: (n: number | null) => void;
  /** Fallback error message when a non-quiet load fails with a non-Error value. */
  loadErrorMessage: string;
  /** Fallback error message when a quiet reload fails with a non-Error value. */
  reloadErrorMessage: string;
};

/**
 * Shared state, loading, serialized action execution, count reporting, and focus restoration
 * for single-level Inbox dedup queues (Album names, Artist names).
 *
 * Construct during component initialisation: it registers effects.
 */
export class DedupQueueController {
  loading = $state(true);
  error = $state<string | null>(null);
  actingKey = $state<string | null>(null);
  actionError = $state<DedupQueueActionError | null>(null);
  historyVersion = $state(0);
  queueContainer = $state<HTMLElement | null>(null);
  readonly queueFocus: QueueFocus;

  #opts: DedupQueueOptions;

  constructor(opts: DedupQueueOptions) {
    this.#opts = opts;
    this.queueFocus = new QueueFocus({
      container: () => this.queueContainer
    });

    // untrack the callback identity — see InboxTagReviewV2 for the loop this avoids.
    $effect(() => {
      const n = this.loading ? null : this.#opts.total();
      untrack(() => this.#opts.oncount?.(n));
    });

    $effect(() => {
      void this.load();
    });
  }

  get total(): number {
    return this.#opts.total();
  }

  async load(quiet = false): Promise<void> {
    try {
      if (!quiet) this.loading = true;
      this.error = null;
      await this.#opts.fetch();
    } catch (err) {
      if (quiet) {
        toast.error(err instanceof Error ? err.message : this.#opts.reloadErrorMessage);
      } else {
        this.error = err instanceof Error ? err.message : this.#opts.loadErrorMessage;
      }
    } finally {
      this.loading = false;
    }
  }

  reloadAll(): Promise<void> {
    this.historyVersion += 1;
    return this.load(true);
  }

  async run(
    key: string,
    action: () => Promise<void>,
    focusOpts?: DedupQueueFocusOptions
  ): Promise<void> {
    if (this.actingKey) return;
    this.queueFocus.capture({ itemKey: key, force: focusOpts?.force, index: focusOpts?.index });
    try {
      this.actingKey = key;
      this.actionError = null;
      await action();
      await this.reloadAll();
    } catch (err) {
      this.actionError = { key, message: err instanceof Error ? err.message : 'Action failed' };
    } finally {
      this.actingKey = null;
      await this.queueFocus.restore();
    }
  }
}
