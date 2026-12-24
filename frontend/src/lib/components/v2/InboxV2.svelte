<script lang="ts">
  import type { Component } from 'svelte';
  import { Loader2 } from '@lucide/svelte';
  import { page } from '$app/state';
  import { isInboxHub, navGroupsFor } from '#lib/nav.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import GroupHubV2 from './GroupHubV2.svelte';
  import { publishInboxQueueCount } from '#lib/stores/nav-badges.svelte.ts';
  import { inboxPreviewStore } from '#lib/stores/inbox-preview.svelte.ts';

  type TabId = 'review' | 'dupes' | 'artists' | 'albums' | 'ai';
  type QueueComponent = Component<{ oncount?: (n: number | null) => void }>;
  type QueueLoader = () => Promise<{ default: QueueComponent }>;

  const QUEUE_LOADERS: Record<TabId, QueueLoader> = {
    review: () => import('./inbox/InboxTagReviewV2.svelte'),
    dupes: () => import('./inbox/InboxDuplicatesV2.svelte'),
    artists: () => import('./inbox/InboxArtistsV2.svelte'),
    albums: () => import('./inbox/InboxAlbumsV2.svelte'),
    ai: () => import('./inbox/InboxAiFlaggedV2.svelte')
  };

  // The active queue is driven by ?tab= so the Inbox hub and
  // browser back/forward all stay in sync. The queues are NAV_GROUPS items (with `inboxTab()`
  // matchers), so those surfaces render them as real links — this component only reads the
  // resulting URL. Falls back to Tag review, also for a queue this account's nav leaves out (the
  // demo account has no Album names; see DEMO_HIDDEN_ITEMS) — the route guard cannot tell the
  // queues apart, since they share /inbox.
  const shown = $derived(
    navGroupsFor(page.data.user)
      .find((g) => g.id === 'inbox')
      ?.items.map((item) => /[?&]tab=([^&]+)/.exec(item.href)?.[1]) ?? []
  );
  const tab = $derived.by<TabId>(() => {
    const t = page.url.searchParams.get('tab');
    return (t === 'dupes' || t === 'artists' || t === 'albums' || t === 'ai') && shown.includes(t)
      ? t
      : 'review';
  });

  // A bare /inbox opens the list of queues (the hub) on every screen size, like /add and /manage:
  // the desktop sidebar links only to /inbox, so the hub is how a desktop reaches the other
  // queues. Every link into a queue carries ?tab=, and a bare /inbox?song= deep link still means
  // Tag review. An account with one queue goes straight to it.
  const showHub = $derived(isInboxHub(page.url) && shown.length > 1);

  $effect(() => {
    void tab;
    void showHub;
    return () => {
      inboxPreviewStore.stop();
    };
  });
</script>

{#snippet loadingQueue()}
  <div
    class="bg-background-grouped flex min-h-0 flex-1 items-center justify-center py-16"
    role="status"
    aria-label="Loading"
  >
    <Loader2 class="text-muted-foreground size-6 animate-spin" aria-hidden="true" />
  </div>
{/snippet}

{#snippet queueLoadError(retry: () => void)}
  <div class="bg-background-grouped flex min-h-0 flex-1 items-center justify-center p-6">
    <LoadErrorState
      variant="empty"
      title="Couldn’t load this queue"
      retryLabel="Try again"
      onRetry={retry}
    />
  </div>
{/snippet}

<!-- No page toolbar here: the hub and each queue draw their own nav bar. The counts on the tab
     bar, the sidebar and the hub come from nav-badges.svelte.ts; the mounted queue reports its
     own size there as soon as it loads and after every decision, so the badge follows an Accept,
     Reject, Keep or Merge at once instead of waiting for the next refresh. -->
<!-- Body: the hub, or only the active queue (keyed so switching unmounts and resets state). -->
{#if showHub}
  <GroupHubV2 group="inbox" />
{:else}
  {#key tab}
    <LazyOverlay
      active={true}
      keepMounted={false}
      load={QUEUE_LOADERS[tab]}
      fallback={loadingQueue}
      error={queueLoadError}
    >
      {#snippet children(QueueView)}
        <QueueView oncount={(n) => publishInboxQueueCount(tab, n)} />
      {/snippet}
    </LazyOverlay>
  {/key}
{/if}
