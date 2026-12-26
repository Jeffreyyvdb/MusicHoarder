<script lang="ts">
  import { onMount, untrack } from 'svelte';
  import { CheckCircle2, Loader2, Music2, RotateCw, Wrench } from '@lucide/svelte';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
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
    type QuarantinedBuildItem,
    type StuckItemsResponse
  } from '#lib/api-client.ts';
  import { toast } from 'svelte-sonner';
  import {
    createPipelineErrorsController,
    type EditableErrorItem
  } from './pipeline-errors-controller.ts';
  import {
    MAIN_CONTENT_SELECTOR,
    captureFocusHandoff,
    captureListRemovalHandoff
  } from '#lib/focus-handoff.ts';

  type Props = {
    initialData?: StuckItemsResponse;
  };

  let { initialData }: Props = $props();

  let failedEnrichment = $state<FailedEnrichmentItem[]>(
    untrack(() => initialData?.failedEnrichment ?? [])
  );
  let quarantined = $state<QuarantinedBuildItem[]>(untrack(() => initialData?.quarantined ?? []));
  let loading = $state(untrack(() => initialData == null));
  let loadError = $state<string | null>(null);
  let retryingAll = $state(false);
  let rebuildingAll = $state(false);
  let busyFailedIds = $state<Set<number>>(new Set());
  let busyQuarantinedIds = $state<Set<number>>(new Set());
  let editTarget = $state<EditableErrorItem | null>(null);
  let editOpen = $state(false);

  const controller = createPipelineErrorsController({
    getState: () => ({
      failedEnrichment,
      quarantined,
      busyFailedIds,
      busyQuarantinedIds
    }),
    setFailedEnrichment: (items) => {
      failedEnrichment = items;
    },
    setQuarantined: (items) => {
      quarantined = items;
    },
    setLoading: (next) => {
      loading = next;
    },
    setLoadError: (next) => {
      loadError = next;
    },
    setRetryingAll: (next) => {
      retryingAll = next;
    },
    setRebuildingAll: (next) => {
      rebuildingAll = next;
    },
    setBusyFailedIds: (ids) => {
      busyFailedIds = ids;
    },
    setBusyQuarantinedIds: (ids) => {
      busyQuarantinedIds = ids;
    },
    setEditTarget: (target) => {
      editTarget = target;
    },
    setEditOpen: (open) => {
      editOpen = open;
    },
    fetchStuckItems,
    resetSongEnrichment,
    resetEnrichmentBatch,
    rebuildQuarantined,
    toast
  });

  let retryAllBtn = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let rebuildAllBtn = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let failedSectionEl = $state<HTMLDivElement | null>(null);
  let quarantinedSectionEl = $state<HTMLDivElement | null>(null);
  let failedListEl = $state<HTMLUListElement | null>(null);
  let quarantinedListEl = $state<HTMLUListElement | null>(null);
  let emptyStateEl = $state<HTMLDivElement | null>(null);

  const totalCount = $derived(failedEnrichment.length + quarantined.length);
  const metaText = $derived.by(() => {
    if (loading) return 'Loading pipeline errors…';
    if (loadError) return 'Could not load';
    if (totalCount === 0) return 'All clear';
    const parts: string[] = [];
    if (failedEnrichment.length > 0) parts.push(`${failedEnrichment.length} failed enrichment`);
    if (quarantined.length > 0) parts.push(`${quarantined.length} quarantined`);
    return parts.join(' · ');
  });

  onMount(() => {
    if (initialData == null) {
      void controller.load();
    }
  });

  type ErrorQueue = 'failed' | 'quarantined';
  type QueueItemMap = {
    failed: FailedEnrichmentItem;
    quarantined: QuarantinedBuildItem;
  };
  type ErrorRowItem = EditableErrorItem & { hasCoverArt: boolean };
  type ErrorRowParams = {
    item: ErrorRowItem;
    errorMessage: string;
    busy: boolean;
    batchBusy: boolean;
    actionLabel: string;
    queue: ErrorQueue;
    onAction: () => void;
  };

  function queueEmptyFallbacks(
    getOtherListEl: () => HTMLUListElement | null,
    getOtherSectionEl: () => HTMLDivElement | null,
    otherActionSelector: string
  ) {
    return [
      () => getOtherListEl()?.querySelector<HTMLElement>(otherActionSelector),
      () => getOtherSectionEl()?.querySelector<HTMLElement>('h2'),
      () => emptyStateEl,
      () => document.querySelector<HTMLElement>(MAIN_CONTENT_SELECTOR)
    ];
  }

  function getQueueFallbacks(queue: ErrorQueue) {
    return queue === 'failed'
      ? queueEmptyFallbacks(
          () => quarantinedListEl,
          () => quarantinedSectionEl,
          '[data-quarantined-rebuild]'
        )
      : queueEmptyFallbacks(
          () => failedListEl,
          () => failedSectionEl,
          '[data-failed-retry]'
        );
  }

  async function handleSingleAction<Q extends ErrorQueue>(queue: Q, item: QueueItemMap[Q]) {
    const isFailed = queue === 'failed';
    const busyIds = isFailed ? busyFailedIds : busyQuarantinedIds;
    const batchBusy = isFailed ? retryingAll : rebuildingAll;
    if (busyIds.has(item.id) || batchBusy) return;

    const getItems = () => (isFailed ? failedEnrichment : quarantined);
    const getListEl = () => (isFailed ? failedListEl : quarantinedListEl);
    const attrName = isFailed ? 'data-failed-retry' : 'data-quarantined-rebuild';

    const keys = getItems().map((x) => x.id);
    const removedIndex = keys.indexOf(item.id);
    const handoff = captureListRemovalHandoff({
      containers: getListEl(),
      keys,
      removedIndex,
      resolveItem: (id) => getListEl()?.querySelector<HTMLElement>(`[${attrName}="${id}"]`),
      fallbacks: getQueueFallbacks(queue)
    });

    if (isFailed) {
      await controller.handleRetrySingle(item as FailedEnrichmentItem);
    } else {
      await controller.handleRebuildSingle(item as QuarantinedBuildItem);
    }

    if (!getItems().some((x) => x.id === item.id)) void handoff.complete();
  }

  async function handleBatchAction(queue: ErrorQueue) {
    const isFailed = queue === 'failed';
    const getItems = () => (isFailed ? failedEnrichment : quarantined);
    const batchBusy = isFailed ? retryingAll : rebuildingAll;
    if (loading || batchBusy || getItems().length === 0) return;

    const handoff = captureFocusHandoff([
      isFailed ? retryAllBtn : rebuildAllBtn,
      isFailed ? failedListEl : quarantinedListEl
    ]);

    if (isFailed) {
      await controller.handleRetryAllFailed();
    } else {
      await controller.handleRebuildAllQuarantined();
    }

    if (getItems().length === 0) {
      void handoff.moveAfterTick(getQueueFallbacks(queue));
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

{#snippet coverThumbnail(item: { id: number; hasCoverArt: boolean })}
  <a
    href={`/track/${item.id}`}
    tabindex="-1"
    aria-hidden="true"
    class="bg-muted flex size-10 shrink-0 items-center justify-center overflow-hidden rounded-md"
  >
    {#if item.hasCoverArt}
      <img src={getSongCoverUrl(item.id)} alt="" loading="lazy" class="size-full object-cover" />
    {:else}
      <Music2 class="text-muted-foreground size-4" aria-hidden="true" />
    {/if}
  </a>
{/snippet}

{#snippet errorRow({
  item,
  errorMessage,
  busy,
  batchBusy,
  actionLabel,
  queue,
  onAction
}: ErrorRowParams)}
  {@const trackContext = item.title.trim() ? `for ${item.title.trim()}` : undefined}
  <li class="flex flex-wrap items-center gap-x-3 gap-y-2 px-4 py-3.5 sm:flex-nowrap">
    <div class="flex min-w-48 flex-1 items-center gap-3">
      {@render coverThumbnail(item)}
      <div class="min-w-0 flex-1">
        <div class="flex items-baseline gap-2">
          <a
            href={`/track/${item.id}`}
            class="text-foreground hover:text-primary mh-target-min focus-ring min-w-0 rounded-xs text-sm font-semibold transition-colors hover:underline"
          >
            <span class="min-w-0 truncate">{item.title}</span>
          </a>
          {#if item.artist}
            <span class="text-muted-foreground min-w-0 truncate text-sm">
              {item.artist}
            </span>
          {/if}
        </div>
        <p class="text-destructive-text mt-0.5 text-xs leading-snug break-words">
          {errorMessage}
        </p>
      </div>
    </div>
    <div class="ml-auto flex shrink-0 items-center gap-1.5 sm:gap-2">
      <Button
        variant="gray"
        size="sm"
        srContext={trackContext}
        disabled={busy || batchBusy}
        onclick={() => controller.openEditTags(item)}
      >
        Edit tags
      </Button>
      <Button
        variant="bordered"
        size="sm"
        srContext={trackContext}
        data-failed-retry={queue === 'failed' ? item.id : undefined}
        data-quarantined-rebuild={queue === 'quarantined' ? item.id : undefined}
        {busy}
        disabled={batchBusy}
        onclick={onAction}
      >
        {#if busy}
          <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
        {/if}
        {actionLabel}
      </Button>
    </div>
  </li>
{/snippet}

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
          bind:ref={retryAllBtn}
          variant="gray"
          class="rounded-full"
          onclick={() => handleBatchAction('failed')}
          busy={retryingAll}
          disabled={loading || failedEnrichment.length === 0}
        >
          {#if retryingAll}
            <Loader2 class="size-4 animate-spin" aria-hidden="true" />
          {:else}
            <RotateCw class="size-4" aria-hidden="true" />
          {/if}
          <span class="max-md:sr-only">Retry all failed</span>
        </Button>
        <Button
          bind:ref={rebuildAllBtn}
          variant="default"
          class="rounded-full"
          onclick={() => handleBatchAction('quarantined')}
          busy={rebuildingAll}
          disabled={loading || quarantined.length === 0}
        >
          {#if rebuildingAll}
            <Loader2 class="size-4 animate-spin" aria-hidden="true" />
          {:else}
            <Wrench class="size-4" aria-hidden="true" />
          {/if}
          <span class="max-md:sr-only">Rebuild quarantined</span>
        </Button>
      {/snippet}
    </PageToolbarV2>

    <div class="mx-auto flex w-full max-w-4xl flex-col gap-6 pt-2 pb-10 md:px-7 md:pt-6">
      {#if loadError}
        <LoadErrorState
          title="Could not load pipeline errors"
          detail={loadError}
          onRetry={() => void controller.load()}
        />
      {:else if loading}
        <SkeletonRegion label="Loading pipeline errors…">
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
        <div bind:this={emptyStateEl} tabindex="-1" class="outline-hidden">
          <EmptyState
            icon={CheckCircle2}
            title="No pipeline errors"
            hint="Every track in your library enriched and built without errors."
          />
        </div>
      {:else}
        {#if failedEnrichment.length > 0}
          <GroupedList.Section
            bind:ref={failedSectionEl}
            headingLevel={2}
            headerTabIndex={-1}
            header="Failed enrichment ({failedEnrichment.length})"
          >
            <ul bind:this={failedListEl} class="divide-separator divide-y">
              {#each failedEnrichment as item (item.id)}
                {@render errorRow({
                  item,
                  errorMessage: item.enrichmentError || 'Enrichment failed',
                  busy: busyFailedIds.has(item.id),
                  batchBusy: retryingAll,
                  actionLabel: 'Retry',
                  queue: 'failed',
                  onAction: () => handleSingleAction('failed', item)
                })}
              {/each}
            </ul>
          </GroupedList.Section>
        {/if}

        {#if quarantined.length > 0}
          <GroupedList.Section
            bind:ref={quarantinedSectionEl}
            headingLevel={2}
            headerTabIndex={-1}
            header="Quarantined builds ({quarantined.length})"
          >
            <ul bind:this={quarantinedListEl} class="divide-separator divide-y">
              {#each quarantined as item (item.id)}
                {@render errorRow({
                  item,
                  errorMessage: formatQuarantinedError(item),
                  busy: busyQuarantinedIds.has(item.id),
                  batchBusy: rebuildingAll,
                  actionLabel: 'Rebuild',
                  queue: 'quarantined',
                  onAction: () => handleSingleAction('quarantined', item)
                })}
              {/each}
            </ul>
          </GroupedList.Section>
        {/if}
      {/if}
    </div>
  </ScrollArea>
</div>

{#if editTarget}
  {@const target = editTarget}
  <LazyOverlay
    active={editOpen}
    load={() => import('#lib/components/v2/EditTrackSheet.svelte')}
    onError={() => (editOpen = false)}
  >
    {#snippet children(EditTrackSheetView)}
      <EditTrackSheetView
        bind:open={editOpen}
        songId={target.id}
        initial={{
          title: target.title,
          artist: target.artist,
          album: target.album,
          fileName: target.fileName
        }}
        onsaved={controller.handleTrackSaved}
      />
    {/snippet}
  </LazyOverlay>
{/if}
