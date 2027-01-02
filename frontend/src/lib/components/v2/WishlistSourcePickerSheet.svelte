<script lang="ts" module>
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

  export const WISHLIST_PICKER_SEARCH_CHANNEL = 'wishlist-source-picker-search';

  export function formatCandidateCountAnnouncement(count: number): string {
    if (count === 0) return 'No matching sources found.';
    if (count === 1) return '1 download candidate found.';
    return `${count} download candidates found.`;
  }

  export function announceCandidateSearchResult(count: number, error: string | null): boolean {
    if (error) return false;
    return liveAnnouncer.announce(formatCandidateCountAnnouncement(count), {
      politeness: 'polite',
      channel: WISHLIST_PICKER_SEARCH_CHANNEL
    });
  }
</script>

<script lang="ts">
  import { ChevronRight, ExternalLink, Loader2, Music2 } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import { describeDownloadError } from '#lib/download-errors.ts';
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

  const hasAdminDetails = $derived(
    Boolean(
      admin && (item?.lastError || (item?.providerAttempts && item.providerAttempts.length > 0))
    )
  );
  const errorSummary = $derived.by(() => {
    if (!item) return null;
    // Anyone but an admin is sent a finished sentence, which the patterns for raw output would misread.
    if (item.lastError)
      return admin
        ? describeDownloadError(item.lastError)
        : { summary: item.lastError, next: null };
    if (admin && item.providerAttempts && item.providerAttempts.length > 0) {
      const attemptText = item.providerAttempts
        .map((attempt) => `${attempt.status} ${attempt.error ?? ''}`)
        .join(' ');
      return describeDownloadError(attemptText);
    }
    return null;
  });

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
      announceCandidateSearchResult(candidates.length, searchError);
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
    const picked = item;
    if (!picked || downloadingId) return;
    downloadingId = candidate.videoId;
    try {
      await runMutation(
        () => retryWishlistItem(picked.id, { sourceUrl: candidate.url, provider: 'yt-dlp' }),
        {
          fallbackError: `Failed to queue “${picked.title}”`,
          onSuccess: () => {
            toast.success(`Queued “${picked.title}” from selected source`);
            onPicked?.(picked.id);
            if (item?.id === picked.id) open = false;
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
      {#if errorSummary}
        <div class="bg-muted border-border rounded-xl border px-3.5 py-2.5 text-xs">
          <p class="text-destructive-text leading-snug font-medium">{errorSummary.summary}</p>
          {#if errorSummary.next}
            <p class="text-muted-foreground mt-0.5 leading-snug">{errorSummary.next}</p>
          {/if}
          {#if hasAdminDetails}
            <details class="group/details text-footnote mt-0.5 md:text-xs">
              <summary
                class="text-muted-foreground hover:text-foreground mh-target-min focus-ring w-fit cursor-pointer list-none gap-1 rounded-sm py-1 select-none pointer-coarse:min-h-11 pointer-coarse:min-w-11 pointer-coarse:py-0 [&::-webkit-details-marker]:hidden"
              >
                Details
                <ChevronRight
                  class="size-3.5 transition-transform group-open/details:rotate-90"
                  aria-hidden="true"
                />
              </summary>
              <div class="border-border mt-1.5 space-y-2 border-t pt-2">
                {#if item.providerAttempts && item.providerAttempts.length > 0}
                  <div class="space-y-1">
                    {#each item.providerAttempts as attempt, idx (`${attempt.provider}-${idx}`)}
                      <div class="text-muted-foreground leading-snug break-words">
                        <span class="text-foreground font-semibold">{attempt.provider}:</span>
                        {' '}{formatAttemptStatus(attempt.status, attempt.error)}
                      </div>
                    {/each}
                  </div>
                {/if}
                {#if item.lastError}
                  <pre
                    class="bg-background text-muted-foreground text-nav-xs max-h-40 overflow-auto rounded-md p-2 font-mono leading-snug break-all whitespace-pre-wrap"
                    >{item.lastError}</pre>
                {/if}
              </div>
            </details>
          {/if}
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
        <Button type="submit" variant="gray" busy={searching} disabled={!query.trim()}>
          {#if searching}
            <Loader2 class="size-4 animate-spin" aria-hidden="true" />
            <span class="sr-only">Searching</span>
          {:else}
            Search
          {/if}
        </Button>
      </form>

      {#if searching}
        <div class="space-y-2.5" role="status" aria-busy="true">
          <span class="sr-only">Searching candidates</span>
          {#each [0, 1, 2] as idx (idx)}
            <div
              class="border-border flex items-center gap-3 rounded-xl border p-2.5"
              aria-hidden="true"
            >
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
          role="alert"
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
          role="status"
          class="text-muted-foreground rounded-xl border border-dashed px-4 py-8 text-center text-sm"
        >
          No matching sources found. Try adjusting the search query above.
        </div>
      {:else}
        <ul class="space-y-2.5" aria-label="Download candidates">
          {#each candidates as candidate (candidate.videoId)}
            {@const selected = selectedId === candidate.videoId}
            {@const downloading = downloadingId === candidate.videoId}
            {@const dur = formatDuration(candidate.durationSeconds)}
            <li
              class={cn(
                'flex items-center gap-3 rounded-xl border p-2.5 transition-colors',
                selected
                  ? 'border-primary bg-primary/8 forced-colors:border-2 forced-colors:border-[Highlight]'
                  : 'border-control-border hover:bg-accent bg-background'
              )}
            >
              <button
                type="button"
                aria-pressed={selected}
                class="focus-ring mh-target-min flex min-w-0 flex-1 cursor-pointer items-center gap-3 rounded-lg text-left"
                onclick={() => (selectedId = candidate.videoId)}
              >
                <span class="bg-muted aspect-video w-20 shrink-0 overflow-hidden rounded-md">
                  {#if candidate.thumbnailUrl}
                    <img
                      src={candidate.thumbnailUrl}
                      alt=""
                      loading="lazy"
                      class="size-full object-cover"
                    />
                  {:else}
                    <span class="flex size-full items-center justify-center">
                      <Music2 class="text-muted-foreground size-4" aria-hidden="true" />
                    </span>
                  {/if}
                </span>
                <span class="min-w-0 flex-1">
                  <span
                    class="text-foreground line-clamp-2 text-sm leading-snug font-medium"
                    title={candidate.title}
                  >
                    {candidate.title}
                  </span>
                  <span
                    class="text-muted-foreground mt-1 flex flex-wrap items-center gap-x-1.5 gap-y-0.5 text-xs"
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
                  </span>
                </span>
              </button>
              <div
                class={cn('flex shrink-0 flex-col items-end gap-1.5', !selected && 'self-start')}
              >
                {#if candidate.url}
                  <Button
                    variant="bordered"
                    size="icon-sm"
                    href={candidate.url}
                    target="_blank"
                    rel="noopener noreferrer"
                    class="text-muted-foreground hover:text-foreground shrink-0 pointer-coarse:size-11"
                    aria-label="Open {candidate.title} on YouTube"
                    title="Open on YouTube"
                  >
                    <ExternalLink class="size-3.5" aria-hidden="true" />
                  </Button>
                {/if}
                {#if selected}
                  <Button
                    variant="default"
                    size="sm"
                    class="shrink-0"
                    busy={downloading}
                    disabled={downloadingId !== null}
                    aria-label={`Download ${candidate.title}`}
                    onclick={() => {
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
