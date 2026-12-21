<script lang="ts" generics="T extends Component<never> = Component">
  import { untrack, type Component, type Snippet } from 'svelte';
  import { toast } from 'svelte-sonner';
  import {
    announceLazyOverlayError,
    announceLazyOverlayLoading
  } from '#lib/components/lazy-overlay-announce.ts';

  /**
   * Loads an interaction-gated overlay or drill-in component on first activation so its chunk stays
   * out of the initial route/layout graph. Once loaded, the component stays mounted by default so
   * `bits-ui` close transitions, focus restoration, and inert-app cleanup run cleanly and later
   * opens are instant. On a failed dynamic import (offline or stale chunk hash after a deploy),
   * the latch is left open so the caller can reset its open flag or trigger `retry()` from the
   * `error` snippet.
   */
  type Props = {
    active: boolean;
    load: () => Promise<{ default: T }>;
    keepMounted?: boolean;
    onError?: (err: unknown) => void;
    errorMessage?: string | null;
    /** Optional polite screen-reader announcement emitted when `active` starts loading the chunk. */
    loadingAnnouncement?: string | null;
    /** Optional assertive screen-reader announcement emitted when the chunk fails to load. */
    errorAnnouncement?: string | null;
    /** Optional `liveAnnouncer` channel key shared by this overlay's opt-in announcements. */
    announceChannel?: string;
    /** Optional render snippet receiving the loaded component so callers can pass props or bindings. */
    children?: Snippet<[T]>;
    /** Optional loading UI shown while `active` is true and the chunk is still being fetched. */
    fallback?: Snippet;
    /** Optional inline error UI shown when the chunk fails to load while `active` remains true. */
    error?: Snippet<[() => void]>;
  };

  const {
    active,
    load,
    keepMounted = true,
    onError,
    errorMessage = "Couldn't load that view. Check your connection and try again.",
    loadingAnnouncement,
    errorAnnouncement,
    announceChannel,
    children,
    fallback,
    error
  }: Props = $props();

  let Loaded = $state.raw<T | null>(null);
  let failed = $state(false);
  let attempt = $state(0);
  let loading = false;
  let destroyed = false;

  function retry() {
    failed = false;
    attempt += 1;
  }

  $effect(() => () => {
    destroyed = true;
  });

  $effect(() => {
    if (!active) {
      failed = false;
      return;
    }
    void attempt;
    if (Loaded || loading || failed) return;
    loading = true;
    announceLazyOverlayLoading(loadingAnnouncement, announceChannel);
    void untrack(() => load())
      .then((mod) => {
        if (!destroyed) Loaded = mod.default;
      })
      .catch((err) => {
        if (destroyed) return;
        failed = true;
        onError?.(err);
        announceLazyOverlayError(errorAnnouncement, announceChannel);
        if (errorMessage) toast.error(errorMessage);
      })
      .finally(() => {
        loading = false;
      });
  });
</script>

{#if Loaded && (keepMounted || active)}
  {#if children}
    {@render children(Loaded)}
  {:else}
    {@const DefaultComponent = Loaded as unknown as Component}
    <DefaultComponent />
  {/if}
{:else if active && failed && error}
  {@render error(retry)}
{:else if active && !failed && fallback}
  {@render fallback()}
{/if}
