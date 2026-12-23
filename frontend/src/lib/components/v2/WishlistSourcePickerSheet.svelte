<script lang="ts">
  import { Loader2, Music2 } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import {
    fetchWishlistCandidates,
    retryWishlistItem,
    type WishlistCandidate,
    type WishlistItem
  } from '#lib/api-client.ts';
  import { toast } from 'svelte-sonner';
  import { runMutation } from '#lib/ui-feedback.ts';
  import { cn } from '#lib/utils.ts';

  let {
    item = null,
    open = $bindable(false),
    admin = false,
    onPicked
  }: {
    item: WishlistItem | null;
    open?: boolean;
    admin?: boolean;
    onPicked?: (itemId: number) => void;
  } = $props();

  let query = $state('');
  let candidates = $state<WishlistCandidate[]>([]);
  let selectedId = $state<string | null>(null);
  let searching = $state(false);
  let searchError = $state<string | null>(null);
  let downloadingId = $state<string | null>(null);
  let abortController: AbortController | null = null;
  let lastOpenedItemId: number | null = null;

  function formatDuration(seconds?: number | null): string {
    if (seconds == null || !Number.isFinite(seconds) || seconds <= 0) return '';
    const mins = Math.floor(seconds / 60);
    const secs = Math.floor(seconds % 60);
    return `${mins}:${secs.toString().padStart(2, '0')}`;
  }

  function formatAttemptStatus(status: string, error?: string | null): string {
    const cleanStatus = status === 'NotFound' ? 'Not found' : status;
    if (error && error.trim().length > 0) {
      return status === 'NotFound' ? error : `${cleanStatus} (${error})`;
    }
    return cleanStatus;
  }

  async function runSearch(targetItem: WishlistItem, searchQuery?: string) {
    abortController?.abort();
    const controller = new AbortController();
    abortController = controller;

    searching = true;
    searchError = null;
    try {
      const res = await fetchWishlistCandidates(targetItem.id, searchQuery, controller.signal);
      if (controller.signal.aborted) return;
      if (res.query && (!searchQuery || searchQuery.trim().length === 0)) {
        query = res.query;
      }
      candidates = res.candidates ?? [];
      selectedId = candidates[0]?.videoId ?? null;
      searchError = res.error ?? null;
    } catch (err) {
      if (controller.signal.aborted) return;
      candidates = [];
      selectedId = null;
      searchError = err instanceof Error ? err.message : 'Candidate search failed.';
    } finally {
      if (!controller.signal.aborted) {
        searching = false;
      }
    }
  }

  $effect(() => {
    if (!open || !item) {
      abortController?.abort();
      abortController = null;
      lastOpenedItemId = null;
      return;
    }
    if (lastOpenedItemId !== item.id) {
      lastOpenedItemId = item.id;
      const defaultQuery = [item.artist, item.title].filter(Boolean).join(' ');
      query = defaultQuery;
      candidates = [];
      selectedId = null;
      searchError = null;
      void runSearch(item, defaultQuery);
    }
  });

  function handleSearchSubmit(e: SubmitEvent) {
    e.preventDefault();
    if (!item) return;
    void runSearch(item, query);
  }

  async function handleDownload(candidate: WishlistCandidate) {
    if (!item || downloadingId) return;
    downloadingId = candidate.videoId;
    try {
      await runMutation(
        () => retryWishlistItem(item.id, { sourceUrl: candidate.url, provider: 'yt-dlp' }),
        {
          fallbackError: `Failed to queue “${item.title}”`,
          onSuccess: () => {
            toast.success(`Queued “${item.title}” from selected source`);
            onPicked?.(item.id);
            open = false;
          }
        }
      );
    } finally {
      downloadingId = null;
    }
  }
</script>

<BottomSheet.Root
  bind:open
  title="Pick source"
  description={item ? `${item.title} · ${item.artist}` : undefined}
  surface="plain"
  class="md:max-w-lg"
  bodyClass="px-5 pb-6 pt-3"
>
  {#if item}
    <div class="flex flex-col gap-4">
      {#if admin && item.providerAttempts && item.providerAttempts.length > 0}
        <div class="bg-muted border-border space-y-1 rounded-xl border px-3.5 py-2.5 text-xs">
          {#each item.providerAttempts as attempt, idx (`${attempt.provider}-${idx}`)}
            <div class="text-muted-foreground leading-snug break-words">
              <span class="text-foreground font-semibold">{attempt.provider}:</span>
              {' '}{formatAttemptStatus(attempt.status, attempt.error)}
            </div>
          {/each}
        </div>
      {:else if item.lastError}
        <div
          class="bg-muted border-border text-destructive-text rounded-xl border px-3.5 py-2.5 text-xs leading-snug"
        >
          {item.lastError}
        </div>
      {/if}

      <form class="flex items-center gap-2" onsubmit={handleSearchSubmit}>
        <Input
          type="search"
          bind:value={query}
          placeholder="Search YouTube…"
          aria-label="Search candidates"
          class="min-w-0 flex-1"
        />
        <Button type="submit" variant="gray" disabled={searching || !query.trim()}>
          {#if searching}
            <Loader2 class="size-4 animate-spin" aria-hidden="true" />
          {:else}
            Search
          {/if}
        </Button>
      </form>

      {#if searching}
        <div class="space-y-2.5" role="status" aria-busy="true" aria-label="Searching candidates">
          {#each [0, 1, 2] as idx (idx)}
            <div class="border-border flex items-center gap-3 rounded-xl border p-2.5">
              <Skeleton class="aspect-video w-20 shrink-0 rounded-md" />
              <div class="min-w-0 flex-1 space-y-1.5">
                <Skeleton class="h-4 w-4/5" />
                <Skeleton class="h-3 w-1/2" />
              </div>
            </div>
          {/each}
        </div>
      {:else if searchError}
        <div
          class="border-destructive/30 bg-destructive/5 text-destructive-text rounded-xl border px-3.5 py-3 text-xs"
        >
          <p>{searchError}</p>
          <Button
            variant="outline"
            size="sm"
            class="mt-2"
            onclick={() => item && void runSearch(item, query)}
          >
            Try again
          </Button>
        </div>
      {:else if candidates.length === 0}
        <div
          class="text-muted-foreground rounded-xl border border-dashed px-4 py-8 text-center text-sm"
        >
          No matching sources found. Try adjusting the search query above.
        </div>
      {:else}
        <ul class="space-y-2.5" role="listbox" aria-label="Download candidates">
          {#each candidates as candidate (candidate.videoId)}
            {@const selected = selectedId === candidate.videoId}
            {@const downloading = downloadingId === candidate.videoId}
            {@const dur = formatDuration(candidate.durationSeconds)}
            <li>
              <div
                role="option"
                tabindex="0"
                aria-selected={selected}
                class={cn(
                  'focus-ring flex cursor-pointer items-center gap-3 rounded-xl border p-2.5 transition-colors',
                  selected
                    ? 'border-primary bg-primary/8 forced-colors:border-2 forced-colors:border-[Highlight]'
                    : 'border-control-border hover:bg-accent bg-background'
                )}
                onclick={() => (selectedId = candidate.videoId)}
                onkeydown={(e) => {
                  if (e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault();
                    selectedId = candidate.videoId;
                  }
                }}
              >
                <div class="bg-muted aspect-video w-20 shrink-0 overflow-hidden rounded-md">
                  {#if candidate.thumbnailUrl}
                    <img
                      src={candidate.thumbnailUrl}
                      alt=""
                      loading="lazy"
                      class="size-full object-cover"
                    />
                  {:else}
                    <div class="flex size-full items-center justify-center">
                      <Music2 class="text-muted-foreground size-4" aria-hidden="true" />
                    </div>
                  {/if}
                </div>
                <div class="min-w-0 flex-1">
                  <div class="text-foreground truncate text-sm font-medium" title={candidate.title}>
                    {candidate.title}
                  </div>
                  <div
                    class="text-muted-foreground mt-0.5 flex items-center gap-1.5 truncate text-xs"
                  >
                    <span class="truncate">{candidate.channel || 'YouTube'}</span>
                    {#if dur}
                      <span aria-hidden="true">·</span>
                      <span class="shrink-0 tabular-nums">{dur}</span>
                    {/if}
                    {#if candidate.isCleanEdit}
                      <span
                        class="bg-warning/15 text-warning-text text-nav-xs shrink-0 rounded px-1.5 py-0.5 font-medium"
                      >
                        Clean edit
                      </span>
                    {/if}
                  </div>
                </div>
                {#if selected}
                  <Button
                    variant="default"
                    size="sm"
                    class="shrink-0"
                    disabled={downloadingId !== null}
                    onclick={(e) => {
                      e.stopPropagation();
                      void handleDownload(candidate);
                    }}
                  >
                    {#if downloading}
                      <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                    {/if}
                    Download
                  </Button>
                {/if}
              </div>
            </li>
          {/each}
        </ul>
      {/if}
    </div>
  {/if}
</BottomSheet.Root>
