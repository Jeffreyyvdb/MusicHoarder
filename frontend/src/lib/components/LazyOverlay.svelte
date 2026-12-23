<script lang="ts" generics="T extends Component<never> = Component">
  import { untrack, type Component, type Snippet } from 'svelte';
  import { isNewBuildLive, reloadApp } from '#lib/app-update.ts';
  import { toastLoadFailure } from '#lib/load-failure-toast.ts';
  import {
    announceLazyOverlayError,
    announceLazyOverlayLoading
  } from '#lib/components/lazy-overlay-announce.ts';
  import {
    createLazyOverlayController,
    type LazyOverlayErrorInfo
  } from './lazy-overlay-controller.ts';

  /**
   * Loads an interaction-gated overlay or drill-in component on first activation so its chunk stays
   * out of the initial route/layout graph. Once loaded, the component stays mounted by default so
   * `bits-ui` close transitions, focus restoration, and inert-app cleanup run cleanly and later
   * opens are instant. Transient import failures perform bounded automatic retries while online,
   * retry once when the browser fires `online`, and then surface either the caller's `error`
   * snippet or a compact default retry control for persistent overlays that omit `onError`.
   * When a deploy replaced this tab's build, retrying cannot work, so the failure offers a refresh.
   */
  type Props = {
    active: boolean;
    load: () => Promise<{ default: T }>;
    keepMounted?: boolean;
    maxAutoRetries?: number;
    retryDelayMs?: number;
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
    error?: Snippet<[() => void, LazyOverlayErrorInfo]>;
  };

  const {
    active,
    load,
    keepMounted = true,
    maxAutoRetries = 1,
    retryDelayMs = 400,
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
  let lastError = $state<unknown>(null);
  let isChunkError = $state(false);
  let updateReady = $state(false);

  const errorInfo = $derived<LazyOverlayErrorInfo>({
    error: lastError,
    isChunkError,
    updateReady,
    reload: reloadApp
  });

  const controller = untrack(() =>
    createLazyOverlayController<T>({
      load: () => load(),
      maxAutoRetries,
      retryDelayMs,
      isNewBuildLive,
      onLoadStart: () => {
        announceLazyOverlayLoading(loadingAnnouncement, announceChannel);
      },
      onLoaded: (component) => {
        Loaded = component;
      },
      onStateChange: (state) => {
        failed = state.failed;
        lastError = state.lastError;
        isChunkError = state.isChunkError;
        updateReady = state.updateReady;
      },
      onExhaustedError: (err) => {
        onError?.(err);
        announceLazyOverlayError(errorAnnouncement, announceChannel);
        if (errorMessage) toastLoadFailure(errorMessage, updateReady);
      }
    })
  );

  function retry() {
    controller.retry();
  }

  $effect(() => {
    const isActive = active;
    untrack(() => controller.setActive(isActive));
  });

  $effect(() => {
    const onOnline = () => controller.handleOnline();
    if (typeof window !== 'undefined') {
      window.addEventListener('online', onOnline);
    }
    return () => {
      if (typeof window !== 'undefined') {
        window.removeEventListener('online', onOnline);
      }
      controller.destroy();
    };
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
  {@render error(retry, errorInfo)}
{:else if active && failed && !onError}
  <div
    role="alert"
    class="border-border bg-card text-card-foreground inline-flex items-center gap-2 rounded-lg border px-3 py-2 text-xs shadow-xs"
  >
    <span class="text-muted-foreground">
      {updateReady ? 'MusicHoarder was updated.' : 'Couldn’t load this view.'}
    </span>
    <button
      type="button"
      onclick={updateReady ? reloadApp : retry}
      class="text-primary focus-visible:ring-ring inline-flex min-h-7 items-center rounded-md px-2 font-medium hover:underline focus-visible:ring-2 focus-visible:outline-hidden"
    >
      {updateReady ? 'Refresh' : 'Retry'}
    </button>
    {#if isChunkError && !updateReady}
      <button
        type="button"
        onclick={reloadApp}
        class="text-muted-foreground hover:text-foreground focus-visible:ring-ring inline-flex min-h-7 items-center rounded-md px-2 font-medium hover:underline focus-visible:ring-2 focus-visible:outline-hidden"
      >
        Reload app
      </button>
    {/if}
  </div>
{:else if active && !failed && fallback}
  {@render fallback()}
{/if}
