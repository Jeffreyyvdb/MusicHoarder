<script lang="ts">
  import { Check, HardDrive, RefreshCw } from '@lucide/svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PaginationControls from '#lib/components/spotify/PaginationControls.svelte';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SegmentedControl } from '#lib/components/ui/segmented-control/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import {
    deleteUnusedFiles,
    listUnusedFiles,
    type UnusedFile,
    type UnusedFilesPage
  } from '#lib/api-client.ts';
  import { formatFileSize } from '#lib/formatters.ts';
  import {
    deletionSummary,
    deletionWarning,
    fileCount,
    MAX_SELECTION,
    unusedFileDetails,
    unusedFileKey,
    unusedFileName
  } from '#lib/unused-files.ts';
  import { cn } from '#lib/utils.ts';

  // Manage → Unused files: stored audio and music videos that no library uses any more. Nothing here
  // is deleted on its own; the admin picks files and confirms. The server checks each one again as it
  // deletes it, so a file that came back into use is kept and counted.

  const PAGE_SIZE = 50;

  // Two orders, each answering one question: what takes the most room, and what has sat longest.
  const SORTS = {
    largest: { label: 'Largest', sort: 'size', direction: 'desc' },
    oldest: { label: 'Unused longest', sort: 'lastUsed', direction: 'asc' }
  } as const;
  type Order = keyof typeof SORTS;

  let order = $state<Order>('largest');
  let page = $state(1);
  let data = $state.raw<UnusedFilesPage | null>(null);
  let loading = $state(true);
  let error = $state<string | null>(null);

  // Kept by key across pages and orders, so a selection can be built up from several.
  let selected = $state.raw(new Map<string, UnusedFile>());
  let confirming = $state(false);
  let deleting = $state(false);
  let outcome = $state<string | null>(null);
  let deleteError = $state<string | null>(null);

  let latest = 0;

  async function load(wanted = page, by: Order = order) {
    const request = ++latest;
    loading = true;
    try {
      const { sort, direction } = SORTS[by];
      let next = await listUnusedFiles({ sort, direction, page: wanted, pageSize: PAGE_SIZE });
      // Deleting the last page's files leaves it empty: step back to the new last page.
      const last = Math.max(1, Math.ceil(next.total / PAGE_SIZE));
      if (next.page > last)
        next = await listUnusedFiles({ sort, direction, page: last, pageSize: PAGE_SIZE });
      if (request !== latest) return;
      data = next;
      page = next.page;
      error = null;
    } catch (e) {
      if (request !== latest) return;
      error = e instanceof Error ? e.message : 'Failed to load unused files';
    } finally {
      if (request === latest) loading = false;
    }
  }

  $effect(() => {
    void load(1, 'largest');
  });

  const selectedBytes = $derived(
    [...selected.values()].reduce((sum, file) => sum + file.sizeBytes, 0)
  );
  const selectedSize = $derived(selectedBytes > 0 ? ` · ${formatFileSize(selectedBytes)}` : '');
  const pageSelected = $derived(
    !!data?.files.length && data.files.every((f) => selected.has(unusedFileKey(f)))
  );
  const full = $derived(selected.size >= MAX_SELECTION);
  const headerMeta = $derived(
    data
      ? `${fileCount(data.total)}${data.total ? ` · ${formatFileSize(data.totalBytes)}` : ''}`
      : error
        ? undefined
        : null
  );

  function toggle(file: UnusedFile) {
    const key = unusedFileKey(file);
    const next = new Map(selected);
    if (!next.delete(key) && next.size < MAX_SELECTION) next.set(key, file);
    selected = next;
  }

  function togglePage() {
    const next = new Map(selected);
    for (const file of data?.files ?? []) {
      const key = unusedFileKey(file);
      if (pageSelected) next.delete(key);
      else if (next.size < MAX_SELECTION) next.set(key, file);
    }
    selected = next;
  }

  function changeOrder(next: Order) {
    order = next;
    void load(1, next);
  }

  async function deleteSelected() {
    confirming = false;
    deleting = true;
    outcome = null;
    deleteError = null;
    try {
      outcome = deletionSummary(await deleteUnusedFiles([...selected.values()]));
      selected = new Map();
    } catch (e) {
      // Some batches may already be gone; the reload shows what is left.
      deleteError = e instanceof Error ? e.message : 'Failed to delete the files';
      selected = new Map();
    } finally {
      deleting = false;
      await load();
    }
  }
</script>

<div class="bg-background-grouped flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2 title="Unused files" meta={headerMeta} grouped>
      {#snippet actions()}
        {#if selected.size > 0 || deleting}
          <Button
            variant="destructive"
            class="rounded-full tabular-nums"
            onclick={() => (confirming = true)}
            disabled={deleting}
          >
            {deleting ? 'Deleting…' : `Delete ${selected.size}${selectedSize}`}
          </Button>
        {/if}
        <Button
          variant="gray"
          class="rounded-full"
          onclick={() => load()}
          disabled={loading || deleting}
        >
          <RefreshCw class={cn(loading && 'animate-spin')} aria-hidden="true" />
          <span class="max-md:sr-only">Refresh</span>
        </Button>
      {/snippet}
    </PageToolbarV2>

    <div
      class="mx-auto flex w-full max-w-3xl flex-col gap-7 px-0 pt-2 pb-8 md:gap-6 md:px-7 md:pt-6"
    >
      <p
        role="status"
        class={cn('text-subheadline px-8 md:px-4 md:text-sm', !outcome && 'sr-only')}
      >
        {outcome}
      </p>
      {#if deleteError}
        <p role="alert" class="text-destructive text-subheadline px-8 md:px-4 md:text-sm">
          {deleteError}
        </p>
      {/if}

      {#if error && !data}
        <LoadErrorState
          variant="row"
          title="Couldn't load unused files"
          detail={error}
          onRetry={() => load()}
          retrying={loading}
        />
      {:else if !data}
        <SkeletonRegion label="Loading unused files…" announceChannel="unused-files-loading">
          <GroupedList.Section>
            {#each Array(4) as _, i (i)}
              <div class="space-y-1.5 px-4 py-2.5">
                <Skeleton class="h-4 w-1/2" />
                <Skeleton class="h-3 w-2/3" />
              </div>
            {/each}
          </GroupedList.Section>
        </SkeletonRegion>
      {:else}
        {#if error}
          <LoadErrorState
            variant="banner"
            title="Couldn't refresh unused files"
            detail={error}
            onRetry={() => load()}
            retrying={loading}
          />
        {/if}
        {#if data.total === 0}
          <EmptyState
            icon={HardDrive}
            title="No unused files"
            hint="Stored files that no library uses any more are listed here, such as the music video of a removed song. Nothing is deleted on its own."
          />
        {:else}
          <div class="flex flex-wrap items-center justify-between gap-3 px-4 md:px-0">
            <SegmentedControl
              role="radiogroup"
              label="Order"
              items={Object.entries(SORTS).map(([value, s]) => ({
                value: value as Order,
                label: s.label,
                disabled: deleting
              }))}
              value={order}
              onValueChange={changeOrder}
            />
            <div class="flex items-center gap-2">
              {#if selected.size > 0}
                <Button
                  variant="ghost"
                  class="rounded-full"
                  onclick={() => (selected = new Map())}
                  disabled={deleting}
                >
                  Clear
                </Button>
              {/if}
              <Button
                variant="gray"
                class="rounded-full"
                onclick={togglePage}
                disabled={deleting || (full && !pageSelected)}
              >
                {pageSelected ? 'Deselect page' : 'Select page'}
              </Button>
            </div>
          </div>

          {#if full}
            <p class="text-subheadline text-muted-foreground px-8 md:px-4 md:text-sm" role="status">
              {MAX_SELECTION} files is the most one deletion takes. Delete these before you select more.
            </p>
          {/if}

          <GroupedList.Section
            header={selected.size > 0 ? `${selected.size} selected${selectedSize}` : 'Files'}
            footer="No library uses these files. Your own music folder and library folder are never listed. Deleting removes the file from this server for good."
          >
            {#each data.files as file (unusedFileKey(file))}
              {@const chosen = selected.has(unusedFileKey(file))}
              <GroupedList.Row
                onclick={() => toggle(file)}
                role="checkbox"
                aria-checked={chosen}
                busy={deleting}
                disabled={full && !chosen}
                class="py-2.5"
              >
                <span class="text-body break-words md:text-sm">{unusedFileName(file)}</span>
                <span class="text-subheadline text-muted-foreground break-words md:text-xs">
                  {unusedFileDetails(file)}
                </span>
                {#snippet trailing()}
                  <span
                    class={cn(
                      'ml-3 flex size-6 items-center justify-center rounded-full border md:size-5',
                      chosen ? 'bg-primary border-primary text-primary-foreground' : 'border-input'
                    )}
                    aria-hidden="true"
                  >
                    <Check
                      class={cn('size-4 md:size-3.5', !chosen && 'invisible')}
                      strokeWidth={3}
                    />
                  </span>
                {/snippet}
              </GroupedList.Row>
            {/each}
          </GroupedList.Section>

          <PaginationControls
            offset={(page - 1) * PAGE_SIZE}
            limit={PAGE_SIZE}
            total={data.total}
            isLoading={loading || deleting}
            onPageChange={(offset) => load(offset / PAGE_SIZE + 1)}
          />
        {/if}
      {/if}
    </div>
  </ScrollArea>
</div>

<AlertDialog.Root bind:open={confirming}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Delete {fileCount(selected.size)}?</AlertDialog.Title>
      <AlertDialog.Description>
        {deletionWarning(selectedBytes)}
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={deleteSelected}>Delete</AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
