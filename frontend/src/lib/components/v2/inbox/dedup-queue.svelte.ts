import { QueueFocus } from '#lib/hooks/queue-focus.svelte.ts';
import { createInboxQueueLoader, type InboxQueueLoader } from './inbox-queue-loader.svelte';
import { publishQueueCount } from './queue-count.svelte';

export type DedupQueueActionError = {
  key: string;
  message: string;
};

export type DedupQueueFocusOptions = {
  force?: boolean;
  index?: number;
};

export type DedupQueueOptions = {
  /**
   * Loads the queue's backing data and returns what puts it into the caller's state. That runs only
   * when no newer load has started, so a slow older answer never replaces a newer one.
   */
  fetch: () => Promise<() => void>;
  /** Total remaining items in the queue (drives `oncount` and empty-state detection). */
  total: () => number;
  /** Optional callback reporting the current queue count (`null` while loading or errored). */
  oncount?: (n: number | null) => void;
  /** Fallback error message when an initial load fails with a non-Error value. */
  loadErrorMessage: string;
  /** Fallback error message when a refresh fails with a non-Error value. */
  reloadErrorMessage: string;
};

/**
 * Shared state, loading, serialized action execution, count reporting, and focus restoration
 * for single-level Inbox dedup queues (Album names, Artist names).
 *
 * Construct during component initialisation: it registers effects.
 */
export class DedupQueueController {
  actingKey = $state<string | null>(null);
  actionError = $state<DedupQueueActionError | null>(null);
  historyVersion = $state(0);
  queueContainer = $state<HTMLElement | null>(null);
  readonly queueFocus: QueueFocus;

  #opts: DedupQueueOptions;
  #loader: InboxQueueLoader<() => void>;

  constructor(opts: DedupQueueOptions) {
    this.#opts = opts;
    this.#loader = createInboxQueueLoader({
      fetch: () => this.#opts.fetch(),
      onSuccess: (apply) => apply(),
      loadErrorMessage: opts.loadErrorMessage,
      reloadErrorMessage: opts.reloadErrorMessage
    });
    this.queueFocus = new QueueFocus({
      container: () => this.queueContainer
    });

    publishQueueCount({
      loading: () => this.loading,
      error: () => this.error,
      count: () => this.#opts.total(),
      oncount: () => this.#opts.oncount
    });

    $effect(() => {
      void this.load();
    });
  }

  get hasLoaded(): boolean {
    return this.#loader.hasLoaded;
  }

  get loading(): boolean {
    return this.#loader.loading;
  }

  get refreshing(): boolean {
    return this.#loader.refreshing;
  }

  get error(): string | null {
    return this.#loader.error;
  }

  get refreshError(): string | null {
    return this.#loader.refreshError;
  }

  get total(): number {
    return this.#opts.total();
  }

  async load(quiet = false): Promise<void> {
    await (quiet ? this.#loader.refresh() : this.#loader.load());
  }

  async refresh(): Promise<void> {
    await this.#loader.refresh();
  }

  async retry(): Promise<void> {
    await this.#loader.retry();
  }

  dismissRefreshError(): void {
    this.#loader.dismissRefreshError();
  }

  async reloadAll(): Promise<void> {
    this.historyVersion += 1;
    await this.#loader.refresh();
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
