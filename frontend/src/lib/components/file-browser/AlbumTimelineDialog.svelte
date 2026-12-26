<script lang="ts">
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { SheetStatusNotice } from '#lib/components/ui/sheet-status-notice/index.ts';
  import TimelineList from '#lib/components/v2/TimelineList.svelte';
  import {
    fetchAlbumTimeline,
    type AlbumTimelineApiEvent,
    type AlbumTimelineResponse
  } from '#lib/api-client.ts';
  import {
    providerColor,
    providerLabel,
    type TimelineEvent,
    type TimelineTint
  } from '#lib/review-helpers.ts';

  type Props = {
    open?: boolean;
    artist: string;
    album: string;
  };
  let { open = $bindable(false), artist, album }: Props = $props();

  let timeline = $state<AlbumTimelineResponse | null>(null);
  let loading = $state(false);
  let loadError = $state<string | null>(null);
  let retryCount = $state(0);

  function retry() {
    retryCount += 1;
  }

  // Fetch lazily on first open; refetch when the dialog targets a different album or retries.
  $effect(() => {
    const a = artist;
    const t = album;
    void retryCount;
    if (!open || !a || !t) return; // closing: what it shows stays until it has slid out
    timeline = null;
    loadError = null;
    let cancelled = false;
    loading = true;
    void fetchAlbumTimeline(a, t)
      .then((result) => {
        if (cancelled) return;
        timeline = result;
      })
      .catch(() => {
        if (cancelled) return;
        loadError = 'Could not load the album timeline.';
      })
      .finally(() => {
        if (!cancelled) loading = false;
      });
    return () => {
      cancelled = true;
    };
  });

  const TINTS: TimelineTint[] = ['ok', 'warn', 'err', 'info', 'neutral'];

  function toTimelineEvent(e: AlbumTimelineApiEvent): TimelineEvent {
    return {
      key: e.key,
      time: e.timeUtc,
      stage: e.stage,
      tint: TINTS.includes(e.tint as TimelineTint) ? (e.tint as TimelineTint) : 'neutral',
      provider: e.provider
        ? { label: providerLabel(e.provider), color: providerColor(e.provider), pct: e.pct ?? null }
        : null,
      description: e.description,
      deltaMs: null
    };
  }

  const events = $derived<TimelineEvent[]>((timeline?.events ?? []).map(toTimelineEvent));
</script>

<!-- A sheet on a phone (content height, up to nearly full), a dialog on desktop. The sheet body
     scrolls, so the timeline needs no scroller of its own. -->
<BottomSheet.Root
  bind:open
  title="Album timeline"
  description="Where “{album}” by {artist} got its data — discovery, providers and library writes."
  bodyClass="px-4 md:px-6"
  class="md:max-w-2xl"
>
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={() => (open = false)}>Done</BottomSheet.Action>
  {/snippet}

  {#if loading}
    <SheetStatusNotice
      kind="loading"
      message="Loading timeline…"
      announce={open}
      announceChannel="album-timeline-loading"
    />
  {:else if loadError}
    <LoadErrorState
      variant="banner"
      class="mx-0"
      title="Couldn't load the album timeline"
      detail={loadError}
      announceChannel="album-timeline-error"
      onRetry={retry}
    />
  {:else if events.length === 0}
    <SheetStatusNotice
      kind="empty"
      message="No events recorded for this album yet."
      announce={open}
      announceChannel="album-timeline-empty"
    />
  {:else}
    <TimelineList {events} showDate />
    <p class="text-footnote text-muted-foreground mt-2 px-1">
      Per-track enrichment is rolled up per provider — open a track’s own timeline for the full
      detail.
    </p>
  {/if}
</BottomSheet.Root>
