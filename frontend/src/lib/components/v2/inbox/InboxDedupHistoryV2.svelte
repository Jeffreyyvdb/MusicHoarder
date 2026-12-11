<script lang="ts">
  import { untrack } from 'svelte';
  import { Loader2, Undo2 } from '@lucide/svelte';
  import { fetchDedupActions, revertDedupAction, type DedupAction } from '#lib/api-client.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { toast } from 'svelte-sonner';
  import { cn } from '#lib/utils.ts';
  import { formatDateTime } from '#lib/formatters.ts';
  import { QueueFocus } from '#lib/hooks/queue-focus.svelte.ts';
  import { dedupKey } from './dedup-undo';

  type Props = {
    /** Bump to reload quietly (after the queue above made or undid a change). */
    refresh?: number;
    /** A revert changed the library; the queue above may have a cluster back. */
    onreverted?: () => void;
  };
  const { refresh = 0, onreverted }: Props = $props();

  let actions = $state<DedupAction[]>([]);
  let loading = $state(true);
  let loadError = $state<string | null>(null);
  let revertError = $state<string | null>(null);
  let reverting = $state<string | null>(null);
  let historyContainer = $state<HTMLElement | null>(null);
  const queueFocus = new QueueFocus({
    container: () => historyContainer,
    fallback: () => historyContainer
  });

  async function load(quiet = false) {
    try {
      if (!quiet) loading = true;
      const res = await fetchDedupActions();
      actions = res.actions ?? [];
      loadError = null;
    } catch (err) {
      loadError = err instanceof Error ? err.message : 'Failed to load action history';
    } finally {
      loading = false;
    }
  }

  // The first run loads; every later bump of `refresh` reloads in place.
  $effect(() => {
    const quiet = refresh > 0;
    untrack(() => void load(quiet));
  });

  async function revert(action: DedupAction) {
    if (reverting != null) return;
    const key = dedupKey(action);
    queueFocus.capture({ itemKey: key });
    try {
      reverting = key;
      revertError = null;
      await revertDedupAction(action.source, action.batchTicks);
      toast.success(`Reverted the ${(SOURCE_LABELS[action.source] ?? 'change').toLowerCase()}`);
      await load(true);
      onreverted?.();
    } catch (err) {
      revertError = err instanceof Error ? err.message : 'Revert failed';
    } finally {
      reverting = null;
      await queueFocus.restore();
    }
  }

  const SOURCE_LABELS: Record<string, string> = {
    'artist-merge': 'Artist merge',
    'album-merge': 'Album merge',
    'artist-credit-split': 'Credit split',
    'album-identity-heal': 'Album heal'
  };

  // The app's one date-and-time style ("Sep 12, 2026, 6:51 AM"), as History and Settings use.
  function when(action: DedupAction): string {
    return formatDateTime(action.createdAtUtc);
  }

  const hasAutoHeal = $derived(actions.some((a) => !a.revertible && !a.reverted));
</script>

{#if !loading && actions.length === 0 && !loadError && !revertError}
  <!-- Nothing to show, nothing to say. -->
{:else}
  <GroupedList.Section
    bind:ref={historyContainer}
    data-queue-root=""
    tabindex={-1}
    class="focus-visible:ring-ring rounded-xl focus-visible:ring-2 focus-visible:outline-hidden"
    header="Recent cleanup actions"
  >
    {#if loadError}
      <LoadErrorState
        variant="row"
        grouped={false}
        title="Couldn't load action history"
        detail={loadError}
        onRetry={() => load()}
        retrying={loading}
      />
    {:else if loading && actions.length === 0}
      <div class="text-body text-muted-foreground flex min-h-11 items-center gap-2 px-4 md:text-sm">
        <Loader2 class="size-4 animate-spin" /> Loading…
      </div>
    {/if}
    {#if revertError}
      <p role="alert" class="text-destructive-text text-subheadline px-4 py-3 md:text-sm">
        {revertError}
      </p>
    {/if}
    {#each actions as action (dedupKey(action))}
      {@const key = dedupKey(action)}
      <GroupedList.Row
        data-queue-item={action.revertible ? key : undefined}
        label={SOURCE_LABELS[action.source] ?? action.source}
        sublabel="{when(action)} · {action.songCount} track{action.songCount === 1
          ? ''
          : 's'}{action.reverted ? ' · Reverted' : ''}"
      >
        {#if action.highlights.length > 0}
          <span
            class={cn(
              'text-footnote text-muted-foreground mt-0.5 line-clamp-2 md:text-xs',
              action.reverted && 'line-through'
            )}
          >
            {action.highlights.join(' · ')}
          </span>
        {/if}
        {#snippet trailing()}
          {#if action.revertible}
            <Button
              variant="outline"
              size="sm"
              class="text-subheadline h-11 gap-1.5 rounded-full px-4 md:h-7 md:rounded-lg md:px-2.5 md:text-xs"
              busy={reverting != null}
              data-queue-focus="revert"
              onclick={() => revert(action)}
            >
              {#if reverting === key}
                <Loader2 class="size-4 animate-spin md:size-3" />
              {:else}
                <Undo2 class="size-4 md:size-3" />
              {/if}
              Revert
            </Button>
          {:else if !action.reverted}
            <span class="text-footnote text-muted-foreground md:text-nav-xs">Auto-heal</span>
          {/if}
        {/snippet}
      </GroupedList.Row>
    {/each}
    {#snippet footer()}
      <!-- The second sentence is an expression so it keeps its leading space: Svelte trims the
           whitespace a block starts with, which glued the two sentences together. -->
      Reverting restores the previous tags and re-tags built files in place — nothing is ever deleted.{hasAutoHeal
        ? ' Album heals can’t be reverted: they converge on their own, so the next pass would re-apply one.'
        : ''}
    {/snippet}
  </GroupedList.Section>
{/if}
