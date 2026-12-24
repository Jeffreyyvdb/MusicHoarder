import { untrack } from 'svelte';
import { searchStatusAnnouncement } from '#lib/announcements.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

export type SearchStatusAnnouncerOptions = {
  /** View-specific channel key passed to `liveAnnouncer.announce`. */
  channel: string;
  /** Current search/filter query text. */
  query: () => string;
  /** Number of items currently shown/matching. */
  shown: () => number;
  /** Total number of items when unfiltered (or current total for server-backed views). */
  total: () => number;
  /** Singular item noun (e.g. `'track'`, `'album'`). */
  singular: string | (() => string);
  /** Plural item noun (e.g. `'tracks'`, `'albums'`). */
  plural: string | (() => string);
  /** Debounce delay in ms for active queries. Defaults to `250`. */
  debounceMs?: number;
  /** Optional loading guard; while true, suppresses announcements until results settle. */
  loading?: () => boolean;
  /** Optional error guard; while true, suppresses announcements. */
  error?: () => boolean;
  /** Optional active guard (e.g. for tabbed or overlay views). Defaults to `true`. */
  enabled?: () => boolean;
};

const DEFAULT_DEBOUNCE_MS = 250;

/**
 * Route debounced search and filter result counts through the root `liveAnnouncer` store.
 *
 * - Stays silent on initial mount (including queries restored from sessionStorage) until the user
 *   changes or clears the query.
 * - Debounces active query updates by 250ms (canceling pending timers on each keystroke and on
 *   component teardown) to avoid assistive technology speech floods.
 * - Announces cleared queries immediately so screen readers confirm the restored total without
 *   moving focus.
 * - Suppresses announcements while `loading()` or `error()` is true so async views announce only
 *   after results settle.
 */
export function useSearchStatusAnnouncer(options: SearchStatusAnnouncerOptions): void {
  const debounceMs = options.debounceMs ?? DEFAULT_DEBOUNCE_MS;
  let initialQuery = untrack(() => options.query().trim());
  let hasFiltered = initialQuery.length > 0;

  const runEffect = () => {
    const isEnabled = options.enabled ? options.enabled() : true;
    if (!isEnabled) return;
    const isLoading = options.loading ? options.loading() : false;
    if (isLoading) return;
    const hasError = options.error ? options.error() : false;
    if (hasError) return;

    const trimmed = options.query().trim();
    const shown = options.shown();
    const total = options.total();
    const singular = typeof options.singular === 'function' ? options.singular() : options.singular;
    const plural = typeof options.plural === 'function' ? options.plural() : options.plural;

    if (initialQuery && trimmed === initialQuery) return;
    initialQuery = '';

    if (!trimmed) {
      if (!hasFiltered) return;
      hasFiltered = false;
      const message = searchStatusAnnouncement({ query: '', shown, total, singular, plural });
      if (message) {
        liveAnnouncer.announce(message, { politeness: 'polite', channel: options.channel });
      }
      return;
    }

    hasFiltered = true;
    const message = searchStatusAnnouncement({ query: trimmed, shown, total, singular, plural });
    if (!message) return;

    const timer = setTimeout(() => {
      liveAnnouncer.announce(message, { politeness: 'polite', channel: options.channel });
    }, debounceMs);

    return () => clearTimeout(timer);
  };

  try {
    $effect(runEffect);
  } catch (err) {
    // Vitest compiles this module in client mode (for $effect.root unit tests) while SSR component
    // tests render .svelte callers in server mode without a client effect root; treat SSR as a no-op.
    if (!(err instanceof Error && err.message.includes('effect_orphan'))) {
      throw err;
    }
  }
}
