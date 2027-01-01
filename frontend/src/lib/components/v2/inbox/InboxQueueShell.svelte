<script lang="ts">
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { untrack, type Snippet } from 'svelte';
  import { ChevronUp, ChevronDown, RefreshCw } from '@lucide/svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { cn } from '#lib/utils.ts';
  import InboxRefreshErrorBanner from './InboxRefreshErrorBanner.svelte';
  import type { QueueSelection } from './queue-selection.svelte';

  type OpenRow = (event: MouseEvent, id: number) => void;

  type Props = {
    compact: boolean;
    loading: boolean;
    hasSelection: boolean;
    selection: QueueSelection;
    title: string;
    meta: string | null;
    listLabel: string;
    prevLabel: string;
    nextLabel: string;
    showCompactStates: boolean;
    showDesktopStates: boolean;
    refreshError?: string | null;
    refreshing?: boolean;
    /** Offers Refresh in the page's menu and toolbar, named this for the toolbar's icon button. */
    refreshLabel?: string;
    onRetryRefresh?: () => void | Promise<void>;
    onDismissRefreshError?: () => void;
    compactListClass?: string;
    desktopListClass?: string;
    desktopListInnerClass?: string;
    queueContainer?: HTMLElement | null;
    listScroller?: HTMLElement | null;
    queueList: Snippet<[openRow: OpenRow]>;
    queueStates: Snippet;
    compactListMore?: Snippet;
    compactListBanner?: Snippet;
    desktopActions?: Snippet;
    detailMore?: Snippet;
    compactDetail: Snippet;
    compactDecisionBar: Snippet;
    desktopDetail: Snippet;
  };

  let {
    compact,
    loading,
    hasSelection,
    selection,
    title,
    meta,
    listLabel,
    prevLabel,
    nextLabel,
    showCompactStates,
    showDesktopStates,
    refreshError = null,
    refreshing = false,
    refreshLabel,
    onRetryRefresh,
    onDismissRefreshError,
    compactListClass,
    desktopListClass,
    desktopListInnerClass = 'p-1.5',
    queueContainer = $bindable<HTMLElement | null>(null),
    listScroller = $bindable<HTMLElement | null>(null),
    queueList,
    queueStates,
    compactListMore,
    compactListBanner,
    desktopActions,
    detailMore,
    compactDetail,
    compactDecisionBar,
    desktopDetail
  }: Props = $props();

  const position = $derived(selection.position);

  // The phone's list unmounts while a detail is pushed; put it back where it was on return.
  let listScrollTop = 0;
  $effect(() => {
    const el = listScroller;
    if (compact && !hasSelection && el && listScrollTop > 0) {
      requestAnimationFrame(() => (el.scrollTop = listScrollTop));
    }
  });
  // Each item opens at its top: the chevrons and an auto-advance reuse the same scroller.
  let detailScroller = $state<HTMLElement | null>(null);
  $effect(() => {
    void selection.selectedId;
    untrack(() => detailScroller?.scrollTo({ top: 0 }));
  });

  function openRow(event: MouseEvent, id: number) {
    if (compact && listScroller) listScrollTop = listScroller.scrollTop;
    selection.onRowClick(event, id);
  }
</script>

{#snippet refreshItem()}
  <DropdownMenu.Item disabled={refreshing} onSelect={() => void onRetryRefresh?.()}>
    <RefreshCw class={cn(refreshing && 'animate-spin')} /> Refresh
  </DropdownMenu.Item>
{/snippet}

{#snippet refreshAction()}
  <Button
    variant="ghost"
    size="icon"
    aria-label={refreshLabel}
    title="Refresh"
    data-queue-fallback=""
    busy={refreshing}
    onclick={() => void onRetryRefresh?.()}
  >
    <RefreshCw class={cn(refreshing && 'animate-spin')} />
  </Button>
{/snippet}

{#snippet chevrons()}
  <Button
    variant="ghost"
    size="icon"
    aria-label={prevLabel}
    disabled={position.prev == null}
    onclick={() => selection.select(position.prev)}
  >
    <ChevronUp />
  </Button>
  <Button
    variant="ghost"
    size="icon"
    aria-label={nextLabel}
    disabled={position.next == null}
    onclick={() => selection.select(position.next)}
  >
    <ChevronDown />
  </Button>
{/snippet}

{#if compact}
  {#if hasSelection}
    <!-- ── Phone: the pushed detail ─────────────────────────────────────────────── -->
    <div
      bind:this={queueContainer}
      data-queue-root=""
      class="bg-background-grouped flex min-h-0 flex-1 flex-col"
    >
      <ScrollArea
        bind:viewportRef={detailScroller}
        class="min-h-0 flex-1"
        viewportClass="overscroll-contain"
      >
        <!-- "5 of 10" alone says nothing about where you are; the queue's name rides under it
             (and follows the heading for VoiceOver). -->
        <PageToolbarV2
          title="{position.position} of {position.total}"
          titleLabel={title}
          meta={title}
          largeTitle={false}
          grouped
          actions={chevrons}
          more={detailMore}
        />
        <div class="flex flex-col gap-7 pt-3 pb-6">
          {@render compactDetail()}
        </div>
      </ScrollArea>

      {@render compactDecisionBar()}
    </div>
  {:else}
    <!-- ── Phone: the queue list ────────────────────────────────────────────────── -->
    <div bind:this={queueContainer} data-queue-root="" class="flex min-h-0 flex-1 flex-col">
      <ScrollArea
        bind:viewportRef={listScroller}
        class={cn('min-h-0 flex-1', compactListClass)}
        viewportClass="overscroll-contain"
      >
        <PageToolbarV2
          {title}
          {meta}
          more={compactListMore ?? (refreshLabel ? refreshItem : undefined)}
        />
        {#if refreshError && onRetryRefresh && onDismissRefreshError}
          <div class="px-4 pb-2">
            <InboxRefreshErrorBanner
              message={refreshError}
              retrying={refreshing}
              onretry={onRetryRefresh}
              ondismiss={onDismissRefreshError}
            />
          </div>
        {/if}
        {#if showCompactStates}
          {@render queueStates()}
        {:else}
          {@render compactListBanner?.()}
          {@render queueList(openRow)}
        {/if}
      </ScrollArea>
    </div>
  {/if}
{:else}
  <!-- ── Desktop: list pane + detail pane ─────────────────────────────────────────── -->
  <div bind:this={queueContainer} data-queue-root="" class="flex min-h-0 flex-1 flex-col">
    <PageToolbarV2
      {title}
      {meta}
      actions={desktopActions ?? (refreshLabel ? refreshAction : undefined)}
    />
    {#if refreshError && onRetryRefresh && onDismissRefreshError}
      <div class="border-separator bg-background border-b px-4 py-2">
        <InboxRefreshErrorBanner
          message={refreshError}
          retrying={refreshing}
          onretry={onRetryRefresh}
          ondismiss={onDismissRefreshError}
        />
      </div>
    {/if}
    {#if showDesktopStates}
      <ScrollArea class="min-h-0 flex-1">
        {@render queueStates()}
      </ScrollArea>
    {:else}
      <!-- The list pane gives up width first (down to 240px) so a narrow window — iPad portrait,
           a laptop with the sidebar open — still leaves the detail room for its actions. -->
      <div
        class="grid min-h-0 flex-1 grid-cols-[clamp(240px,30%,320px)_minmax(0,1fr)] overflow-hidden"
      >
        <aside
          aria-label={listLabel}
          class="border-separator bg-surface-sunken flex min-h-0 flex-col border-r"
        >
          <ScrollArea
            bind:viewportRef={listScroller}
            class={cn('min-h-0 flex-1', desktopListClass)}
          >
            <div class={desktopListInnerClass}>
              {#if loading}
                {@render queueStates()}
              {:else}
                {@render queueList(openRow)}
              {/if}
            </div>
          </ScrollArea>
        </aside>

        {#if hasSelection}
          <!-- The pane lays itself out by its own width (a container), not the window's: under
               36rem the header's buttons and the action bar wrap onto their own rows instead of
               being cut off by the pane's overflow. -->
          <div class="@container flex min-h-0 min-w-0 flex-col overflow-hidden">
            {@render desktopDetail()}
          </div>
        {/if}
      </div>
    {/if}
  </div>
{/if}
