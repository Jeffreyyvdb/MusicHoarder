<script lang="ts">
  import { onMount } from 'svelte';
  import { ChevronRight, Loader2, Play, ScanSearch, Square, VolumeX } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LinearProgress } from '#lib/components/ui/progress/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import {
    SegmentedControl,
    tabpanelProps,
    type SegmentedControlItem
  } from '#lib/components/ui/segmented-control/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import {
    ApiError,
    fetchCleanEditProgress,
    fetchCleanEdits,
    isPermissionError,
    retryCleanEditSearch,
    setCleanEditKept,
    startCleanEditCheck,
    stopCleanEditCheck,
    toPlayerSong,
    updateSettings,
    type CleanEditItem,
    type CleanEditList,
    type CleanEditProgress
  } from '#lib/api-client.ts';
  import {
    cleanEditRetryAnnouncement,
    cleanEditScanCompleteAnnouncement,
    cleanEditScanProgressAnnouncement,
    cleanEditScanStartAnnouncement,
    cleanEditScanStoppingAnnouncement
  } from '#lib/announcements.ts';
  import {
    automaticReplacementDescription,
    evidenceLine,
    notCheckedCount,
    progressLine,
    replacementLine,
    shouldShowRetry,
    verdictLabel,
    VERDICT_ROWS
  } from '#lib/clean-edits.ts';
  import {
    captureFocusHandoff,
    captureListRemovalHandoff,
    MAIN_CONTENT_SELECTOR
  } from '#lib/focus-handoff.ts';
  import { poll } from '#lib/poll.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { artistOf } from '#lib/track-list-view.svelte.ts';

  // Clean edits: built songs that are a label's clean edit, or have muted words, although the
  // explicit original exists. The page is one scroller. A run compares each file with the free
  // previews of both editions, about three seconds a song, and survives leaving the page: the run
  // lives on the server, so the page only follows it.

  type FilterTab = 'active' | 'kept';

  const PAGE = 200;
  const SCAN_ANNOUNCE_CHANNEL = 'clean-edits-scan';
  const SCAN_PROGRESS_THROTTLE_MS = 15000;

  let list = $state<CleanEditList | null>(null);
  let progress = $state<CleanEditProgress | null>(null);
  let loading = $state(true);
  let error = $state<string | null>(null);
  let loadingMore = $state(false);
  let filterTab = $state<FilterTab>('active');
  let autoReplaceSaving = $state(false);
  let keepingIds = $state<ReadonlySet<number>>(new Set());
  let retryingIds = $state<ReadonlySet<number>>(new Set());

  let checkButtonRef = $state<HTMLElement | null>(null);
  let stopButtonRef = $state<HTMLElement | null>(null);
  let filterHeaderRef = $state<HTMLElement | null>(null);
  let foundPanelRef = $state<HTMLElement | null>(null);

  function findRowElement(songId: number): HTMLElement | null {
    return (
      foundPanelRef?.querySelector<HTMLElement>(`[data-clean-edit-song-id="${songId}"]`) ?? null
    );
  }

  function findKeepButton(songId: number): HTMLElement | null {
    return findRowElement(songId)?.querySelector<HTMLElement>('[data-clean-edit-keep]') ?? null;
  }

  function findFilterTab(): HTMLElement | null {
    return (
      filterHeaderRef?.querySelector<HTMLElement>('[role="tab"][tabindex="0"], [role="tab"]') ??
      null
    );
  }

  function findMainContent(): HTMLElement | null {
    return typeof document !== 'undefined'
      ? document.querySelector<HTMLElement>(MAIN_CONTENT_SELECTOR)
      : null;
  }

  let stopRunPoll: (() => void) | null = null;
  let destroyed = false;
  function stopPolling() {
    stopRunPoll?.();
    stopRunPoll = null;
  }

  const running = $derived(progress?.running ?? false);

  async function load(count = PAGE, tab: FilterTab = filterTab) {
    try {
      const latest = await fetchCleanEdits(count, 0, tab === 'kept');
      if (destroyed || tab !== filterTab) return;
      list = latest;
      error = null;
    } catch (e) {
      error = e instanceof Error ? e.message : 'Failed to load the clean edit check';
    } finally {
      loading = false;
    }
  }

  async function retryLoad() {
    if (loading) return;
    loading = true;
    await load();
  }

  async function selectFilter(next: FilterTab) {
    if (next === filterTab) return;
    filterTab = next;
    await load(PAGE, next);
  }

  async function toggleAutomaticReplacement(next: boolean) {
    if (!list || autoReplaceSaving) return;
    const previous = list.automaticReplacementEnabled ?? true;
    autoReplaceSaving = true;
    list = { ...list, automaticReplacementEnabled: next };
    try {
      await updateSettings({ downloads: { automaticExplicitUpgrades: next } });
      if (destroyed) return;
      await load(Math.max(PAGE, list?.items.length ?? 0), filterTab);
    } catch (e) {
      if (!destroyed && list) {
        list = { ...list, automaticReplacementEnabled: previous };
      }
      toast.error('Could not update automatic replacement', {
        description: e instanceof Error ? e.message : undefined
      });
    } finally {
      autoReplaceSaving = false;
    }
  }

  async function toggleKeep(item: CleanEditItem) {
    if (!list || keepingIds.has(item.songId)) return;
    const nextKept = !(item.kept ?? false);
    const rowEl = findRowElement(item.songId);
    const removedIndex = list.items.findIndex((row) => row.songId === item.songId);
    const handoff = captureListRemovalHandoff({
      containers: rowEl,
      keys: list.items.map((row) => row.songId),
      removedIndex,
      resolveItem: (songId) => findKeepButton(songId) ?? findRowElement(songId),
      fallbacks: [findFilterTab, findMainContent]
    });
    keepingIds = new Set([...keepingIds, item.songId]);
    try {
      await setCleanEditKept(item.songId, nextKept);
      if (destroyed || !list) return;
      const delta = nextKept ? 1 : -1;
      const activeTotal = Math.max(0, (list.activeTotal ?? list.foundTotal) - delta);
      const keptTotal = Math.max(0, (list.keptTotal ?? 0) + delta);
      const remaining = list.items.filter((row) => row.songId !== item.songId);
      list = {
        ...list,
        activeTotal,
        keptTotal,
        foundTotal: filterTab === 'kept' ? keptTotal : activeTotal,
        items: remaining
      };
      void handoff.complete();
      toast.success(nextKept ? 'Kept as clean edit' : 'Restored to active clean edits');
    } catch (e) {
      toast.error(nextKept ? 'Could not keep clean edit' : 'Could not restore clean edit', {
        description: e instanceof Error ? e.message : undefined
      });
    } finally {
      const updated = new Set(keepingIds);
      updated.delete(item.songId);
      keepingIds = updated;
    }
  }

  async function retryItem(item: CleanEditItem) {
    if (!list || !item.canRetry || retryingIds.has(item.songId)) return;
    const rowEl = findRowElement(item.songId);
    const retryBtn = rowEl?.querySelector<HTMLElement>('[data-clean-edit-retry]') ?? rowEl;
    const handoff = captureFocusHandoff(retryBtn);
    retryingIds = new Set([...retryingIds, item.songId]);
    try {
      const result = await retryCleanEditSearch(item.songId);
      if (destroyed || !list) return;
      list = {
        ...list,
        items: list.items.map((row) =>
          row.songId === item.songId
            ? { ...row, explicitVersion: result.explicitVersion, canRetry: false }
            : row
        )
      };
      liveAnnouncer.announce(
        cleanEditRetryAnnouncement(
          item.title,
          replacementLine({ explicitVersion: result.explicitVersion })
        ),
        { channel: 'clean-edits-retry' }
      );
      void handoff.moveAfterTick([
        () => findKeepButton(item.songId),
        findFilterTab,
        findMainContent
      ]);
    } catch (e) {
      toast.error('Could not retry explicit search', {
        description: e instanceof Error ? e.message : undefined
      });
    } finally {
      const updated = new Set(retryingIds);
      updated.delete(item.songId);
      retryingIds = updated;
    }
  }

  async function showMore() {
    if (!list || loadingMore) return;
    const tab = filterTab;
    loadingMore = true;
    try {
      const next = await fetchCleanEdits(PAGE, list.items.length, tab === 'kept');
      if (destroyed || !list || tab !== filterTab) return;
      // A running check can add a song earlier in the A to Z order, which shifts the next page by
      // one: drop a row already on screen rather than show it, and key it, twice.
      const shown = new Set(list.items.map((item) => item.songId));
      list = {
        ...next,
        items: [...list.items, ...next.items.filter((item) => !shown.has(item.songId))]
      };
    } catch (e) {
      toast.error('Could not load more', {
        description: e instanceof Error ? e.message : undefined
      });
    } finally {
      loadingMore = false;
    }
  }

  function follow() {
    if (stopRunPoll || destroyed) return;
    stopRunPoll = poll(async () => {
      try {
        const latest = await fetchCleanEditProgress();
        if (destroyed) return;
        const wasRunning = progress?.running ?? false;
        const completionHandoff =
          wasRunning && !latest.running ? captureFocusHandoff(stopButtonRef) : null;
        progress = latest;
        if (completionHandoff) {
          void completionHandoff.moveAfterTick([() => checkButtonRef, findMainContent]);
        }
        await load(Math.max(PAGE, list?.items.length ?? 0));
        if (destroyed) return;
        // Read after the await: a check started meanwhile must keep this poll going.
        if (!progress?.running) {
          stopPolling();
          if (wasRunning) {
            liveAnnouncer.announce(
              cleanEditScanCompleteAnnouncement(activeTotal, latest.stoppedReason),
              { channel: SCAN_ANNOUNCE_CHANNEL }
            );
          }
        } else if (!progress.stopping) {
          liveAnnouncer.announce(cleanEditScanProgressAnnouncement(progress), {
            channel: SCAN_ANNOUNCE_CHANNEL,
            throttleMs: SCAN_PROGRESS_THROTTLE_MS
          });
        }
      } catch {
        // A failed poll is tried again on the next tick; giving up would leave Stop showing for a
        // run that has long finished.
      }
    }, 3000);
  }

  async function refresh() {
    let finishedDuringRefresh = false;
    let stoppedReason: string | null | undefined;
    try {
      const latest = await fetchCleanEditProgress();
      if (destroyed) return;
      const wasRunning = progress?.running ?? false;
      finishedDuringRefresh = wasRunning && !latest.running;
      stoppedReason = latest.stoppedReason;
      const completionHandoff = finishedDuringRefresh ? captureFocusHandoff(stopButtonRef) : null;
      progress = latest;
      if (completionHandoff) {
        void completionHandoff.moveAfterTick([() => checkButtonRef, findMainContent]);
      }
    } catch {
      // The list below still refreshes; the next poll catches the progress up.
    }
    await load(Math.max(PAGE, list?.items.length ?? 0));
    if (destroyed) return;
    if (finishedDuringRefresh && !progress?.running) {
      stopPolling();
      liveAnnouncer.announce(cleanEditScanCompleteAnnouncement(activeTotal, stoppedReason), {
        channel: SCAN_ANNOUNCE_CHANNEL
      });
    } else if (progress?.running) {
      follow();
    }
  }

  onMount(() => {
    songsStore.revalidate();
    void (async () => {
      try {
        progress = await fetchCleanEditProgress();
      } catch (e) {
        error = e instanceof Error ? e.message : 'Failed to load the clean edit check';
      }
      await load();
      if (!destroyed && progress?.running) follow();
    })();
    return () => {
      destroyed = true;
      stopPolling();
    };
  });

  async function start() {
    const emptyAction =
      list?.items.length === 0 ? foundPanelRef?.querySelector<HTMLElement>('button') : null;
    const handoff = captureFocusHandoff([checkButtonRef, emptyAction]);
    let alreadyRunning = false;
    try {
      progress = await startCleanEditCheck();
    } catch (err) {
      // Already running (another tab, or this one before a reload): follow that run.
      if (err instanceof ApiError && err.status === 409) {
        alreadyRunning = true;
        progress = await fetchCleanEditProgress();
      } else {
        if (isPermissionError(err)) toast.error(err instanceof Error ? err.message : 'Not allowed');
        else
          toast.error('Could not start the check', {
            description: err instanceof Error ? err.message : undefined
          });
        return;
      }
    }
    if (destroyed) return;
    if (progress?.running) {
      liveAnnouncer.announce(cleanEditScanStartAnnouncement(alreadyRunning), {
        channel: SCAN_ANNOUNCE_CHANNEL
      });
      void handoff.moveAfterTick([() => stopButtonRef, () => checkButtonRef, findMainContent]);
      follow();
    }
  }

  async function stop() {
    if (progress?.stopping) return;
    const handoff = captureFocusHandoff(stopButtonRef);
    try {
      progress = await stopCleanEditCheck();
      if (destroyed) return;
      if (progress?.running) {
        liveAnnouncer.announce(cleanEditScanStoppingAnnouncement(), {
          channel: SCAN_ANNOUNCE_CHANNEL
        });
      } else {
        stopPolling();
        void handoff.moveAfterTick([() => checkButtonRef, findMainContent]);
        await load(Math.max(PAGE, list?.items.length ?? 0));
        if (!destroyed) {
          liveAnnouncer.announce(
            cleanEditScanCompleteAnnouncement(activeTotal, progress?.stoppedReason),
            { channel: SCAN_ANNOUNCE_CHANNEL }
          );
        }
      }
    } catch (err) {
      toast.error('Could not stop the check', {
        description: err instanceof Error ? err.message : undefined
      });
    }
  }

  const playable = $derived(
    (list?.items ?? []).flatMap((item) => {
      const song = songsStore.songsById.get(item.songId);
      return song ? [song] : [];
    })
  );

  function play(songId: number) {
    const index = playable.findIndex((song) => song.id === songId);
    if (index < 0) return;
    void playerStore.startQueue(
      playable.map((song) => toPlayerSong(song, artistOf(song))),
      index,
      { source: { label: 'Clean edits', href: '/clean-edits' } }
    );
  }

  const activeTotal = $derived(list ? (list.activeTotal ?? list.foundTotal) : 0);
  const keptTotal = $derived(list ? (list.keptTotal ?? 0) : 0);
  const autoReplaceEnabled = $derived(list?.automaticReplacementEnabled ?? true);

  const filterItems = $derived<SegmentedControlItem<FilterTab>[]>([
    { value: 'active', label: 'Active', count: activeTotal },
    { value: 'kept', label: 'Kept', count: keptTotal }
  ]);

  const headerMeta = $derived.by(() => {
    if (progress) {
      const line = progressLine(progress);
      if (line) return line;
    }
    if (!list) return loading ? null : undefined;
    return `${activeTotal.toLocaleString()} found · ${list.eligible.toLocaleString()} built songs`;
  });

  const notChecked = $derived(list ? notCheckedCount(list.counts, list.eligible) : 0);
  const checkedAny = $derived(list ? list.eligible - notChecked > 0 : false);
</script>

<!-- One scroller; the nav bar is its first child. -->
<div class="bg-background-grouped flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
    <PageToolbarV2 title="Clean edits" meta={headerMeta} grouped>
      {#snippet actions()}
        {#if running}
          <Button
            bind:ref={stopButtonRef}
            variant="gray"
            class="rounded-full"
            onclick={stop}
            busy={Boolean(progress?.stopping)}
          >
            <Square aria-hidden="true" />
            <span class="max-md:sr-only">Stop</span>
          </Button>
        {:else}
          <Button bind:ref={checkButtonRef} class="rounded-full" onclick={start}>
            <ScanSearch aria-hidden="true" />
            <span class="max-md:sr-only">Check library</span>
          </Button>
        {/if}
      {/snippet}
      {#snippet more(DropdownMenu)}
        <DropdownMenu.Item onSelect={refresh}>Refresh</DropdownMenu.Item>
      {/snippet}
    </PageToolbarV2>

    <div class="mx-auto flex w-full max-w-4xl flex-col gap-7 pt-2 pb-8 md:gap-6 md:px-7 md:pt-6">
      <p class="text-subheadline text-muted-foreground px-8 md:px-4 md:text-sm">
        Finds songs that are a label’s clean edit, or have words muted, although the explicit
        original exists. Each built file is compared with the free previews of both editions from
        iTunes and Deezer, about three seconds a song.
      </p>

      {#if running && progress}
        <div class="px-8 md:px-4">
          <LinearProgress
            label="Clean edit check progress"
            value={progress.processed}
            max={Math.max(progress.total, 1)}
          />
        </div>
      {/if}

      {#if error}
        <LoadErrorState
          variant={list ? 'banner' : 'row'}
          title="Couldn't load the clean edit check"
          detail={error}
          onRetry={retryLoad}
          retrying={loading}
        />
      {/if}
      {#if loading && !list && !error}
        <SkeletonRegion label="Loading clean edit check…">
          <GroupedList.Section>
            {#each Array(5) as _, i (i)}
              <div class="flex items-center justify-between px-4 py-3">
                <Skeleton class="h-4 w-32" />
                <Skeleton class="h-4 w-10" />
              </div>
            {/each}
          </GroupedList.Section>
        </SkeletonRegion>
      {:else if list}
        <GroupedList.Section>
          <SwitchRow
            label="Automatic replacement"
            sublabel={automaticReplacementDescription(
              list.hasUpgradeProvider ?? false,
              list.hasLosslessUpgradeProvider ?? false
            )}
            checked={autoReplaceEnabled}
            busy={autoReplaceSaving}
            onCheckedChange={(v) => void toggleAutomaticReplacement(v)}
          />
        </GroupedList.Section>

        <div class="flex flex-col gap-1.5">
          <div
            bind:this={filterHeaderRef}
            class="mx-4 flex flex-wrap items-center justify-between gap-2 px-4 md:mx-0"
          >
            <h2 id="clean-edits-found-heading" class="text-footnote text-muted-foreground">
              Found
            </h2>
            <SegmentedControl
              idPrefix="clean-edits-found"
              label="Filter found tracks"
              items={filterItems}
              value={filterTab}
              onValueChange={(next) => void selectFilter(next)}
              class="w-auto min-w-44"
            />
          </div>

          <div bind:this={foundPanelRef} {...tabpanelProps('clean-edits-found', filterTab)}>
            <GroupedList.Section
              footer={
                list.foundTotal > 0
                  ? filterTab === 'kept'
                    ? 'Clean edits you chose to keep, A to Z by artist. Automatic replacement skips these until restored.'
                    : 'Songs whose file is not the explicit original, A to Z by artist.'
                  : undefined
              }
            >
              {#if list.items.length === 0}
                {#if filterTab === 'kept'}
                  <EmptyState
                    icon={VolumeX}
                    title="No kept clean edits"
                    hint="Tracks you choose to keep as clean edits appear here and are skipped by automatic replacement."
                  />
                {:else}
                  <EmptyState
                    icon={VolumeX}
                    title={checkedAny ? 'No clean edits found' : 'Nothing checked yet'}
                    hint={
                      checkedAny
                        ? keptTotal > 0
                          ? 'Every active clean edit has been kept or replaced.'
                          : 'Every song checked so far follows its explicit original, or could not be told apart.'
                        : 'Check library compares each built song with its explicit and clean previews.'
                    }
                    action={
                      checkedAny || running ? undefined : { label: 'Check library', onclick: start }
                    }
                  />
                {/if}
              {:else}
                {#each list.items as item (item.songId)}
                  {@const available = songsStore.songsById.has(item.songId)}
                  {@const replacement = replacementLine(item)}
                  {@const showRetry = shouldShowRetry(item)}
                  <div
                    data-clean-edit-song-id={item.songId}
                    class="after:bg-separator relative flex min-h-14 items-center gap-1.5 py-1.5 pr-2 pl-1 after:absolute after:right-0 after:bottom-0 after:left-14 after:h-(--hairline) last:after:hidden"
                  >
                    <button
                      type="button"
                      class="text-primary hover:bg-accent focus-visible:ring-ring flex size-11 shrink-0 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden disabled:opacity-40"
                      aria-label={`Play ${item.title ?? 'song'}`}
                      disabled={!available}
                      onclick={() => play(item.songId)}
                    >
                      <Play class="size-5" aria-hidden="true" />
                    </button>
                    <a
                      href={`/track/${item.songId}`}
                      class="hover:bg-accent focus-visible:ring-ring flex min-w-0 flex-1 items-center gap-2 rounded-lg py-1.5 pr-2 pl-2 focus-visible:ring-2 focus-visible:outline-hidden"
                    >
                      <span class="flex min-w-0 flex-1 flex-col">
                        <span class="flex min-w-0 items-center gap-1.5">
                          <span class="text-body truncate font-medium md:text-sm">
                            {item.title ?? '—'}
                          </span>
                          <span
                            class="text-caption-1 bg-warning/6 text-warning-text dark:bg-warning/15 shrink-0 rounded-full px-1.5 py-px"
                          >
                            {verdictLabel(item.verdict)}
                          </span>
                        </span>
                        <span class="text-subheadline text-muted-foreground truncate md:text-xs">
                          {item.artist ?? '—'}{item.album ? ` · ${item.album}` : ''}
                        </span>
                        <span class="text-footnote text-muted-foreground line-clamp-2 md:text-xs">
                          {evidenceLine(item)}
                        </span>
                        {#if replacement}
                          <span
                            class="text-footnote text-foreground line-clamp-2 pt-0.5 font-medium md:text-xs"
                          >
                            {replacement}
                          </span>
                        {/if}
                      </span>
                    </a>
                    <div class="flex shrink-0 items-center gap-1">
                      {#if showRetry}
                        <Button
                          variant="gray"
                          size="sm"
                          busy={retryingIds.has(item.songId)}
                          disabled={!item.canRetry}
                          data-clean-edit-retry=""
                          aria-label={`Retry explicit search for ${item.title ?? 'song'}`}
                          onclick={() => void retryItem(item)}
                        >
                          Retry
                        </Button>
                      {/if}
                      <Button
                        variant="ghost"
                        size="sm"
                        busy={keepingIds.has(item.songId)}
                        data-clean-edit-keep=""
                        aria-label={
                          item.kept
                            ? `Restore ${item.title ?? 'song'} to active clean edits`
                            : `Keep ${item.title ?? 'song'} as clean edit`
                        }
                        onclick={() => void toggleKeep(item)}
                      >
                        {item.kept ? 'Restore' : 'Keep'}
                      </Button>
                      <a
                        href={`/track/${item.songId}`}
                        tabindex="-1"
                        aria-hidden="true"
                        class="text-muted-foreground-dim hover:text-foreground flex size-7 items-center justify-center rounded-md"
                      >
                        <ChevronRight class="size-4" aria-hidden="true" />
                      </a>
                    </div>
                  </div>
                {/each}
                {#if list.items.length < list.foundTotal}
                  <GroupedList.Row
                    label={
                      loadingMore
                        ? 'Loading…'
                        : `Show more (${(list.foundTotal - list.items.length).toLocaleString()} left)`
                    }
                    onclick={showMore}
                    busy={loadingMore}
                  >
                    {#snippet trailing()}
                      {#if loadingMore}
                        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
                      {/if}
                    {/snippet}
                  </GroupedList.Row>
                {/if}
              {/if}
            </GroupedList.Section>
          </div>
        </div>

        <GroupedList.Section
          headingLevel={2}
          header="Every verdict"
          footer="A check that failed, for instance when a catalog did not answer, is tried again next time."
        >
          {#each VERDICT_ROWS as row (row.verdict)}
            <GroupedList.Row label={row.label} sublabel={row.meaning}>
              {#snippet trailing()}
                <span class="text-body text-muted-foreground tabular-nums">
                  {(list?.counts[row.verdict] ?? 0).toLocaleString()}
                </span>
              {/snippet}
            </GroupedList.Row>
          {/each}
          <GroupedList.Row
            label="Not checked yet"
            sublabel="Built songs without a check for their current file."
          >
            {#snippet trailing()}
              <span class="text-body text-muted-foreground tabular-nums">
                {notChecked.toLocaleString()}
              </span>
            {/snippet}
          </GroupedList.Row>
        </GroupedList.Section>
      {/if}
    </div>
  </ScrollArea>
</div>
