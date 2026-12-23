<script lang="ts">
  import { onMount } from 'svelte';
  import { CheckCircle2, Loader2, Music2, RotateCw, Wrench } from '@lucide/svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import {
    fetchStuckItems,
    rebuildQuarantined,
    getSongCoverUrl,
    resetEnrichmentBatch,
    resetSongEnrichment,
    type FailedEnrichmentItem,
    type QuarantinedBuildItem
  } from '#lib/api-client.ts';
  import { toast } from 'svelte-sonner';
  import { runMutation } from '#lib/ui-feedback.ts';

  let failedEnrichment = $state<FailedEnrichmentItem[]>([]);
  let quarantined = $state<QuarantinedBuildItem[]>([]);
  let loading = $state(true);
  let loadError = $state<string | null>(null);
  let retryingAll = $state(false);
  let rebuildingAll = $state(false);
  let busyFailedIds = $state<Set<number>>(new Set());
  let busyQuarantinedIds = $state<Set<number>>(new Set());

  const totalCount = $derived(failedEnrichment.length + quarantined.length);
  const metaText = $derived.by(() => {
    if (loading) return 'Loading pipeline errors…';
    if (totalCount === 0) return 'All clear';
    const parts: string[] = [];
    if (failedEnrichment.length > 0) parts.push(`${failedEnrichment.length} failed enrichment`);
    if (quarantined.length > 0) parts.push(`${quarantined.length} quarantined`);
    return parts.join(' · ');
  });

  async function load() {
    loading = true;
    loadError = null;
    try {
      const res = await fetchStuckItems();
      failedEnrichment = res.failedEnrichment ?? [];
      quarantined = res.quarantined ?? [];
    } catch (err) {
      loadError = err instanceof Error ? err.message : 'Failed to load pipeline errors.';
    } finally {
      loading = false;
    }
  }

  onMount(() => {
    void load();
  });

  async function handleRetrySingle(item: FailedEnrichmentItem) {
    busyFailedIds = new Set([...busyFailedIds, item.id]);
    try {
      await runMutation(() => resetSongEnrichment(item.id, true), {
        fallbackError: `Failed to retry “${item.title}”`,
        onSuccess: () => {
          toast.success(`Re-queued “${item.title}” for enrichment`);
          failedEnrichment = failedEnrichment.filter((x) => x.id !== item.id);
        }
      });
    } finally {
      const next = new Set(busyFailedIds);
      next.delete(item.id);
      busyFailedIds = next;
    }
  }

  async function handleRetryAllFailed() {
    if (failedEnrichment.length === 0) return;
    retryingAll = true;
    try {
      await runMutation(() => resetEnrichmentBatch('failed', true), {
        fallbackError: 'Failed to retry failed tracks',
        onSuccess: async (r) => {
          toast.success(
            r.resetCount > 0
              ? `Re-queued ${r.resetCount} failed track${r.resetCount === 1 ? '' : 's'} for enrichment`
              : 'No failed tracks to retry'
          );
          await load();
        }
      });
    } finally {
      retryingAll = false;
    }
  }

  async function handleRebuildSingle(item: QuarantinedBuildItem) {
    busyQuarantinedIds = new Set([...busyQuarantinedIds, item.id]);
    try {
      await runMutation(() => rebuildQuarantined([item.id]), {
        fallbackError: `Failed to rebuild “${item.title}”`,
        onSuccess: () => {
          toast.success(`Re-queued “${item.title}” for library build`);
          quarantined = quarantined.filter((x) => x.id !== item.id);
        }
      });
    } finally {
      const next = new Set(busyQuarantinedIds);
      next.delete(item.id);
      busyQuarantinedIds = next;
    }
  }

  async function handleRebuildAllQuarantined() {
    if (quarantined.length === 0) return;
    rebuildingAll = true;
    try {
      await runMutation(() => rebuildQuarantined(), {
        fallbackError: 'Failed to rebuild quarantined tracks',
        onSuccess: async (r) => {
          toast.success(
            r.reset > 0
              ? `Re-queued ${r.reset} quarantined track${r.reset === 1 ? '' : 's'} and started build`
              : 'No quarantined tracks to rebuild'
          );
          await load();
        }
      });
    } finally {
      rebuildingAll = false;
    }
  }

  function formatQuarantinedError(item: QuarantinedBuildItem): string {
    const attempts =
      item.libraryBuildAttempts > 0
        ? `after ${item.libraryBuildAttempts} attempt${item.libraryBuildAttempts === 1 ? '' : 's'}`
        : null;
    if (item.libraryBuildError && attempts) {
      return `${item.libraryBuildError} · ${attempts}`;
    }
    return item.libraryBuildError ?? `Library build failed ${attempts ?? ''}`.trim();
  }
</script>

<div class="bg-background-grouped flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2
      title="Errors"
      meta={metaText}
      back={{ label: 'Pipeline', href: '/pipeline' }}
      grouped
    >
      {#snippet actions()}
        <Button
          variant="gray"
          class="rounded-full"
          onclick={handleRetryAllFailed}
          disabled={loading || retryingAll || failedEnrichment.length === 0}
        >
          {#if retryingAll}
            <Loader2 class="size-4 animate-spin" aria-hidden="true" />
          {:else}
            <RotateCw class="size-4" aria-hidden="true" />
          {/if}
          <span>Retry all failed</span>
        </Button>
        <Button
          variant="default"
          class="rounded-full"
          onclick={handleRebuildAllQuarantined}
          disabled={loading || rebuildingAll || quarantined.length === 0}
        >
          {#if rebuildingAll}
            <Loader2 class="size-4 animate-spin" aria-hidden="true" />
          {:else}
            <Wrench class="size-4" aria-hidden="true" />
          {/if}
          <span>Rebuild quarantined</span>
        </Button>
      {/snippet}
    </PageToolbarV2>

    <div class="mx-auto flex w-full max-w-4xl flex-col gap-6 pt-2 pb-10 md:px-7 md:pt-6">
      {#if loadError}
        <LoadErrorState title="Could not load pipeline errors" detail={loadError} onRetry={load} />
      {:else if loading}
        <SkeletonRegion label="Loading pipeline errors…" announceChannel="pipeline-errors-loading">
          <GroupedList.Section headingLevel={2} header="Loading errors">
            <div class="divide-separator divide-y">
              {#each [0, 1, 2] as idx (idx)}
                <div class="flex items-center gap-3 px-4 py-3.5">
                  <Skeleton class="size-10 shrink-0 rounded-md" />
                  <div class="min-w-0 flex-1 space-y-2">
                    <Skeleton class="h-4 w-48" />
                    <Skeleton class="h-3.5 w-64" />
                  </div>
                  <Skeleton class="h-8 w-16 rounded-md" />
                </div>
              {/each}
            </div>
          </GroupedList.Section>
        </SkeletonRegion>
      {:else if totalCount === 0}
        <EmptyState
          icon={CheckCircle2}
          title="No pipeline errors"
          hint="Every track in your library enriched and built without errors."
        />
      {:else}
        {#if failedEnrichment.length > 0}
          <GroupedList.Section
            headingLevel={2}
            header="Failed enrichment ({failedEnrichment.length})"
          >
            <ul class="divide-separator divide-y">
              {#each failedEnrichment as item (item.id)}
                {@const busy = busyFailedIds.has(item.id)}
                <li class="flex items-center gap-3 px-4 py-3.5">
                  <div
                    class="bg-muted flex size-10 shrink-0 items-center justify-center overflow-hidden rounded-md"
                  >
                    {#if item.hasCoverArt}
                      <img
                        src={getSongCoverUrl(item.id)}
                        alt=""
                        loading="lazy"
                        class="size-full object-cover"
                      />
                    {:else}
                      <Music2 class="text-muted-foreground size-4" aria-hidden="true" />
                    {/if}
                  </div>
                  <div class="min-w-0 flex-1">
                    <div class="flex items-baseline gap-2 truncate">
                      <span class="text-foreground truncate text-sm font-semibold">
                        {item.title}
                      </span>
                      {#if item.artist}
                        <span class="text-muted-foreground truncate text-sm">
                          {item.artist}
                        </span>
                      {/if}
                    </div>
                    <p class="text-destructive-text mt-0.5 text-xs leading-snug break-words">
                      {item.enrichmentError || 'Enrichment failed'}
                    </p>
                  </div>
                  <Button
                    variant="outline"
                    size="sm"
                    class="shrink-0"
                    disabled={busy || retryingAll}
                    onclick={() => handleRetrySingle(item)}
                  >
                    {#if busy}
                      <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                    {/if}
                    Retry
                  </Button>
                </li>
              {/each}
            </ul>
          </GroupedList.Section>
        {/if}

        {#if quarantined.length > 0}
          <GroupedList.Section headingLevel={2} header="Quarantined builds ({quarantined.length})">
            <ul class="divide-separator divide-y">
              {#each quarantined as item (item.id)}
                {@const busy = busyQuarantinedIds.has(item.id)}
                <li class="flex items-center gap-3 px-4 py-3.5">
                  <div class="min-w-0 flex-1">
                    <div class="flex items-baseline gap-2 truncate">
                      <span class="text-foreground truncate text-sm font-semibold">
                        {item.title}
                      </span>
                      {#if item.artist}
                        <span class="text-muted-foreground truncate text-sm">
                          {item.artist}
                        </span>
                      {/if}
                    </div>
                    <p class="text-destructive-text mt-0.5 text-xs leading-snug break-words">
                      {formatQuarantinedError(item)}
                    </p>
                  </div>
                  <Button
                    variant="outline"
                    size="sm"
                    class="shrink-0"
                    disabled={busy || rebuildingAll}
                    onclick={() => handleRebuildSingle(item)}
                  >
                    {#if busy}
                      <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                    {/if}
                    Rebuild
                  </Button>
                </li>
              {/each}
            </ul>
          </GroupedList.Section>
        {/if}
      {/if}
    </div>
  </ScrollArea>
</div>
