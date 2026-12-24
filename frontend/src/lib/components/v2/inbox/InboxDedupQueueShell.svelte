<script lang="ts">
  import type { Snippet } from 'svelte';
  import { Check, Loader2, RefreshCw } from '@lucide/svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { cn } from '#lib/utils.ts';
  import InboxDedupHistoryV2 from './InboxDedupHistoryV2.svelte';
  import InboxQueueStates from './InboxQueueStates.svelte';
  import InboxRefreshErrorBanner from './InboxRefreshErrorBanner.svelte';
  import type { DedupQueueController } from './dedup-queue.svelte';

  type CardErrorSnippet = Snippet<[key: string]>;

  type Props = {
    controller: DedupQueueController;
    title: string;
    meta?: string | null;
    refreshLabel: string;
    loadingLabel: string;
    emptyTitle: string;
    emptyBody: Snippet;
    children: Snippet<[cardError: CardErrorSnippet]>;
  };

  const {
    controller,
    title,
    meta,
    refreshLabel,
    loadingLabel,
    emptyTitle,
    emptyBody,
    children
  }: Props = $props();
</script>

{#snippet refreshAction()}
  <Button
    variant="ghost"
    size="icon"
    aria-label={refreshLabel}
    title="Refresh"
    data-queue-fallback=""
    busy={controller.refreshing}
    onclick={() => void controller.refresh()}
  >
    <RefreshCw class={cn(controller.refreshing && 'animate-spin')} />
  </Button>
{/snippet}

{#snippet cardError(key: string)}
  {#if controller.actionError?.key === key}
    <span role="alert" class="text-destructive-text mt-1 block">
      {controller.actionError.message}
    </span>
  {/if}
{/snippet}

<!-- A single-level list of decision cards at every width (no push). -->
<div
  bind:this={controller.queueContainer}
  data-queue-root=""
  class="bg-background-grouped flex min-h-0 flex-1 flex-col"
>
  <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
    <PageToolbarV2 {title} {meta} grouped actions={refreshAction} />

    <div class="mx-auto flex w-full max-w-3xl flex-col gap-7 pt-2 pb-8 md:px-6 md:pt-6">
      {#if controller.refreshError}
        <div class="px-4 md:px-0">
          <InboxRefreshErrorBanner
            message={controller.refreshError}
            retrying={controller.refreshing}
            onretry={() => controller.retry()}
            ondismiss={() => controller.dismissRefreshError()}
          />
        </div>
      {/if}

      {#if controller.loading}
        <div
          role="status"
          class="text-body text-muted-foreground flex items-center justify-center gap-2 py-16 md:text-sm"
        >
          <Loader2 class="size-5 animate-spin" />
          {loadingLabel}
        </div>
      {:else if controller.error}
        <InboxQueueStates
          state="error"
          message={controller.error}
          onretry={() => controller.retry()}
        />
      {:else if controller.total === 0}
        <InboxQueueStates state="empty" icon={Check} title={emptyTitle}>
          {@render emptyBody()}
        </InboxQueueStates>
      {:else}
        {@render children(cardError)}
      {/if}

      {#if !controller.loading}
        <InboxDedupHistoryV2
          refresh={controller.historyVersion}
          onreverted={() => void controller.refresh()}
        />
      {/if}
    </div>
  </ScrollArea>
</div>
