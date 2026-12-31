<script lang="ts">
  import { untrack } from 'svelte';
  import {
    Check,
    CircleCheck,
    RefreshCw,
    Sparkles,
    ChevronRight,
    Copy,
    TriangleAlert,
    Info,
    History,
    Loader2,
    Pencil
  } from '@lucide/svelte';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import {
    fetchAllQualitySongs,
    fetchQualitySongs,
    fetchEnrichmentDetail,
    dismissQualitySongFlag,
    undismissQualitySongFlag,
    enrichSong,
    formatEnrichmentStatusLabel,
    type QualitySongRow,
    type QualityVerdict
  } from '#lib/api-client.ts';
  import { publishInboxQueueCount } from '#lib/stores/nav-badges.svelte.ts';
  import { issueLabel } from '#lib/quality-ui.ts';
  import { formatDate } from '#lib/formatters.ts';
  import { coverUrlForSongId } from './song-cover';
  import { DYNAMIC_TYPE_CHANGE, dynamicTypeScale } from '#lib/dynamic-type.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { QueueFocus } from '#lib/hooks/queue-focus.svelte.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import * as Tooltip from '#lib/components/ui/tooltip/index.ts';
  import { toast } from 'svelte-sonner';
  import { cn } from '#lib/utils.ts';
  import InboxDecisionBar from './InboxDecisionBar.svelte';
  import InboxPreviewButton from './InboxPreviewButton.svelte';
  import InboxQueueRow from './InboxQueueRow.svelte';
  import InboxQueueShell from './InboxQueueShell.svelte';
  import InboxQueueStates from './InboxQueueStates.svelte';
  import InboxTrackDetailMenu from './InboxTrackDetailMenu.svelte';
  import InboxVirtualList from './InboxVirtualList.svelte';
  import { inboxRowHeight } from './virtual-window';
  import { createInboxQueueLoader } from './inbox-queue-loader.svelte';
  import { qualityRowToPlayerSong } from './inbox-preview';
  import { QueueSelection } from './queue-selection.svelte';
  import { publishQueueCount } from './queue-count.svelte';
  import { nextAfterDecision } from './queue-selection';
  import { copySongDossierWithToast } from './track-detail-actions';

  type Props = { oncount?: (n: number | null) => void };
  const { oncount }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  let editOpen = $state(false);

  let offenders = $state<QualitySongRow[]>([]);
  let configured = $state(true);
  let queueContainer = $state<HTMLElement | null>(null);
  let listScroller = $state<HTMLElement | null>(null);
  let virtualList = $state<{
    scrollToKey: (
      key: string | number,
      opts?: { align?: 'nearest' | 'start' | 'center' }
    ) => boolean;
  } | null>(null);
  let typeScale = $state(dynamicTypeScale());
  $effect(() => {
    const onChange = () => (typeScale = dynamicTypeScale());
    window.addEventListener(DYNAMIC_TYPE_CHANGE, onChange);
    return () => window.removeEventListener(DYNAMIC_TYPE_CHANGE, onChange);
  });
  const rowH = $derived(inboxRowHeight(compact, typeScale));
  const queueFocus = new QueueFocus({
    container: () => queueContainer,
    items: () => offenderIds
  });

  const loader = createInboxQueueLoader({
    fetch: async () => {
      // "AI flagged" = every track the grader marked Wrong / Questionable, worst first (the
      // server's order) — the whole queue, not the overview's top-50 sample.
      const flagged = await fetchAllQualitySongs('wrong-or-questionable');
      // Only an empty queue needs to know whether grading has run at all (its empty-state copy),
      // and one row of the full graded list answers that.
      const isConfigured = flagged.length > 0 || (await fetchQualitySongs('all', 0, 1)).total > 0;
      return { flagged, configured: isConfigured };
    },
    onSuccess: (next) => {
      configured = next.configured;
      offenders = next.flagged;
    },
    loadErrorMessage: 'Failed to load AI grades',
    reloadErrorMessage: 'Failed to reload AI grades'
  });

  publishQueueCount({
    loading: () => loader.loading,
    error: () => loader.error,
    count: () => offenders.length,
    oncount: () => oncount
  });

  $effect(() => {
    void loader.load();
  });

  const offenderIds = $derived(offenders.map((o) => o.songId));
  const selection = new QueueSelection({
    tab: 'ai',
    param: 'song',
    ids: () => offenderIds,
    compact: () => compact,
    ready: () => !loader.loading
  });
  const selected = $derived(offenders.find((o) => o.songId === selection.selectedId) ?? null);

  // Keep the selected row mounted and scrolled into view for deep links (?song=) and auto-advance.
  let initialScrolled = false;
  $effect(() => {
    const id = selection.selectedId;
    const list = virtualList;
    const count = offenders.length;
    if (id == null || !list || count === 0) return;
    untrack(() => {
      list.scrollToKey(id, { align: initialScrolled ? 'nearest' : 'center' });
      initialScrolled = true;
    });
  });

  // One status signal: a small coloured dot AND the verdict word — colour never carries it alone.
  function verdictDot(v: QualityVerdict | undefined): string {
    switch (v) {
      case 'Wrong':
        return 'bg-destructive';
      case 'Questionable':
        return 'bg-warning';
      default:
        return 'bg-muted-foreground-dim';
    }
  }

  // The grader rates each issue low / medium / high (older grades said minor / major). Each level
  // is a word and a glyph, never a dot colour alone.
  type Severity = 'high' | 'medium' | 'low';
  function severityOf(severity: string | null | undefined): Severity {
    const v = severity?.toLowerCase();
    if (v === 'high' || v === 'major') return 'high';
    if (v === 'low' || v === 'minor') return 'low';
    return 'medium';
  }
  const SEVERITY: Record<
    Severity,
    { word: string; icon: typeof Info; tile?: string; text: string }
  > = {
    high: {
      word: 'High',
      icon: TriangleAlert,
      tile: 'bg-destructive/12 text-destructive-text',
      text: 'text-destructive-text'
    },
    medium: {
      word: 'Medium',
      icon: TriangleAlert,
      tile: 'bg-warning/15 text-warning-text',
      text: 'text-warning-text'
    },
    low: { word: 'Low', icon: Info, text: 'text-muted-foreground' }
  };

  function reviewHref(songId: number): string {
    return `/inbox?tab=review&song=${songId}`;
  }
  function timelineHref(songId: number): string {
    return `/track/${songId}`;
  }

  // "Open in review" only leads somewhere while the track is waiting in Tag review — and an
  // AI-graded track is usually built (Matched), so most of the time it is not. The status at
  // grade time is history; the live one comes from the track's enrichment detail, fetched for
  // the item on screen. Unknown yet: the timeline, which always exists. Unreadable: offer
  // review anyway (Tag review says so if the track is not there).
  let liveStatus = $state<Record<number, string | null>>({});
  $effect(() => {
    const id = selection.selectedId;
    if (id == null) return;
    untrack(() => {
      if (id in liveStatus) return;
      fetchEnrichmentDetail(id)
        .then((d) => (liveStatus = { ...liveStatus, [id]: d.enrichmentStatus ?? '' }))
        .catch(() => (liveStatus = { ...liveStatus, [id]: null }));
    });
  });
  function reviewable(songId: number): boolean {
    if (!(songId in liveStatus)) return false;
    const status = liveStatus[songId];
    return status === null || status.toLowerCase() === 'needsreview';
  }

  // The item's resolving action. A track waiting in Tag review is fixed there (Open in review);
  // a built one the grader calls wrong is fixed by matching it again from its original tags
  // (Re-enrich — the timeline's own action), which lands it in Tag review if the providers still
  // disagree. The grade itself stays until the next grading pass.
  let reenriching = $state<number | null>(null);
  async function reenrich(songId: number) {
    if (reenriching != null) return;
    queueFocus.capture({ itemKey: songId, control: 'resolve' });
    reenriching = songId;
    try {
      const r = await enrichSong(songId, true);
      const d = await fetchEnrichmentDetail(songId).catch(() => null);
      liveStatus = { ...liveStatus, [songId]: d ? (d.enrichmentStatus ?? '') : null };
      const said: Record<string, string> = {
        Matched: 'Re-enriched — matched again',
        NeedsReview: 'Re-enriched — it’s waiting in Tag review',
        Failed: 'Re-enriched — no provider found a match',
        Skipped: 'Re-enrich skipped this track'
      };
      toast.success(said[r.outcome] ?? `Re-enriched: ${r.outcome}`);
    } catch (err) {
      toast.error('Could not re-enrich this track', {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      reenriching = null;
      await queueFocus.restore();
    }
  }

  let dismissing = $state<number | null>(null);
  async function dismissFlag(item: QualitySongRow) {
    if (dismissing != null || reenriching != null) return;
    queueFocus.capture({ itemKey: item.songId });
    dismissing = item.songId;
    try {
      await dismissQualitySongFlag(item.songId);
      const next = nextAfterDecision(item.songId, offenderIds);
      offenders = offenders.filter((o) => o.songId !== item.songId);
      selection.select(next);
      if (next != null) virtualList?.scrollToKey(next);
      publishInboxQueueCount('ai', offenders.length);
      const title = item.title ?? item.fileName;
      toast.success(`Dismissed AI flag for “${title}”`, {
        duration: 10_000,
        action: { label: 'Undo', onClick: () => void undoDismissFlag(item, title) }
      });
    } catch (err) {
      toast.error('Could not dismiss AI flag', {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      dismissing = null;
      await queueFocus.restore();
    }
  }

  async function undoDismissFlag(item: QualitySongRow, title: string) {
    try {
      await undismissQualitySongFlag(item.songId);
      await loader.load();
      publishInboxQueueCount('ai', offenders.length);
      selection.select(item.songId);
      virtualList?.scrollToKey(item.songId);
      toast.success(`Restored AI flag for “${title}”`);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Undo failed');
    }
  }

  function algorithmRows(o: QualitySongRow): { l: string; v: string; mono?: boolean }[] {
    return [
      { l: 'Title', v: o.title ?? '—' },
      { l: 'Artist', v: o.artist ?? '—' },
      { l: 'Album', v: o.album ?? '—' },
      { l: 'Source', v: o.sourcePath, mono: true },
      { l: 'Destination', v: o.destinationPathPreview ?? '(not written)', mono: true },
      { l: 'Status when graded', v: formatEnrichmentStatusLabel(o.enrichmentStatusAtGrade) }
    ];
  }

  const meta = $derived(
    loader.loading || loader.error ? null : `${offenders.length} flagged by AI`
  );
</script>

<!-- One line of text after the dot, so the separators are evenly spaced (a second flex item
     would sit a gap away from the score instead of a space). -->
{#snippet verdictLine(o: QualitySongRow, after = '')}
  <span
    class={cn('size-2 shrink-0 rounded-full md:size-1.5', verdictDot(o.verdict))}
    aria-hidden="true"
  ></span>
  <span class="min-w-0 truncate tabular-nums">
    {o.verdict} · {o.score}/100{after ? ` · ${after}` : ''}
  </span>
{/snippet}

{#snippet queueList(openRow: (event: MouseEvent, id: number) => void)}
  <InboxVirtualList
    bind:this={virtualList}
    items={offenders}
    getKey={(o) => o.songId}
    itemHeight={rowH}
    scrollEl={listScroller}
    listLabel="Flagged tracks"
  >
    {#snippet row(o, index, top, height)}
      <div
        role="listitem"
        aria-setsize={offenders.length}
        aria-posinset={index + 1}
        style="top: {top}px; height: {height}px;"
        class="absolute inset-x-0 md:pb-0.5"
      >
        <InboxQueueRow
          href={selection.href(o.songId)}
          onclick={(e) => openRow(e, o.songId)}
          selected={selection.selectedId === o.songId}
          {compact}
          eager
          virtual
          lastInGroup={index === offenders.length - 1}
          cover={{
            artist: o.artist ?? 'Unknown',
            title: o.title ?? o.fileName,
            url: coverUrlForSongId(o.songId)
          }}
          title={o.title ?? o.fileName}
        >
          {#snippet detail()}
            {@render verdictLine(o, o.artist ?? '—')}
          {/snippet}
        </InboxQueueRow>
      </div>
    {/snippet}
  </InboxVirtualList>
{/snippet}

{#snippet refreshItem()}
  <DropdownMenu.Item disabled={loader.refreshing} onSelect={() => void loader.load()}>
    <RefreshCw class={cn(loader.refreshing && 'animate-spin')} /> Refresh
  </DropdownMenu.Item>
{/snippet}

{#snippet refreshAction()}
  <Button
    variant="ghost"
    size="icon"
    aria-label="Refresh AI grades"
    title="Refresh"
    data-queue-fallback=""
    busy={loader.refreshing}
    onclick={() => void loader.load()}
  >
    <RefreshCw class={cn(loader.refreshing && 'animate-spin')} />
  </Button>
{/snippet}

<!-- The secondary actions, as Tag review has them: the bottom bar keeps the one that resolves
     the item. -->
{#snippet detailMore()}
  {#if selected}
    <DropdownMenu.Item onSelect={() => (editOpen = true)}><Pencil /> Edit tags</DropdownMenu.Item>
    <InboxTrackDetailMenu songId={selected.songId} />
  {/if}
{/snippet}

<!-- The resolving action (see reenrich). Until the track's live status is known it waits,
     disabled, rather than offering one action and swapping it for the other. -->
{#snippet resolveAction(songId: number, cls: string, iconCls: string)}
  {#if reviewable(songId)}
    <Button href={reviewHref(songId)} class={cls} data-queue-focus="resolve">
      <span class="truncate">Open in review</span>
      <ChevronRight class={iconCls} />
    </Button>
  {:else}
    <Button
      class={cls}
      data-queue-focus="resolve"
      disabled={!(songId in liveStatus)}
      busy={reenriching != null}
      onclick={() => void reenrich(songId)}
    >
      {#if reenriching === songId}
        <Loader2 class="{iconCls} animate-spin" />
      {:else}
        <RefreshCw class={iconCls} />
      {/if}
      <span class="truncate">Re-enrich</span>
    </Button>
  {/if}
{/snippet}

{#snippet queueStates()}
  {#if loader.loading}
    <InboxQueueStates state="loading" label="Loading AI grades…" {compact} />
  {:else if loader.error}
    <InboxQueueStates state="error" message={loader.error} onretry={() => void loader.load()} />
  {:else}
    <InboxQueueStates
      state="empty"
      icon={configured ? Check : Sparkles}
      title={configured ? 'Nothing flagged by AI' : 'AI grading not run yet'}
    >
      {#if configured}
        The quality grader hasn't marked any tracks Wrong or Questionable.
      {:else}
        Run AI quality grading from the
        <a href="/quality" class="mh-inline-link">AI quality</a> page to surface enrichments that
        look wrong.
      {/if}
    </InboxQueueStates>
  {/if}
{/snippet}

<InboxQueueShell
  bind:queueContainer
  bind:listScroller
  {compact}
  loading={loader.loading}
  hasSelection={selected != null}
  {selection}
  title="AI flagged"
  {meta}
  listLabel="Flagged tracks"
  prevLabel="Previous flagged track"
  nextLabel="Next flagged track"
  showCompactStates={loader.loading || loader.error != null || offenders.length === 0}
  showDesktopStates={!loader.loading && (loader.error != null || offenders.length === 0)}
  refreshError={loader.refreshError}
  refreshing={loader.refreshing}
  onRetryRefresh={() => void loader.load()}
  onDismissRefreshError={loader.dismissRefreshError}
  {queueList}
  {queueStates}
  compactListMore={refreshItem}
  desktopActions={refreshAction}
  {detailMore}
>
  {#snippet compactDetail()}
    {#if selected}
      <GroupedList.Section footer="Graded {formatDate(selected.gradedAtUtc)}">
        <div class="flex items-center gap-3 px-4 py-3">
          <Cover
            artist={selected.artist ?? 'Unknown'}
            title={selected.title ?? selected.fileName}
            coverUrl={coverUrlForSongId(selected.songId)}
            size={60}
            corner={6}
            dprCap={3}
          />
          <div class="min-w-0 flex-1">
            <h2
              tabindex="-1"
              data-queue-detail-heading=""
              class="text-headline focus-visible:ring-ring line-clamp-2 rounded-sm break-words focus-visible:ring-2 focus-visible:outline-hidden"
            >
              {selected.title ?? selected.fileName}
            </h2>
            {#if selected.artist}
              <p class="text-subheadline text-muted-foreground truncate">{selected.artist}</p>
            {/if}
            <p class="text-subheadline mt-0.5 flex items-center gap-1.5 tabular-nums">
              {@render verdictLine(selected)}
            </p>
          </div>
          <InboxPreviewButton song={qualityRowToPlayerSong(selected)} compact />
        </div>
      </GroupedList.Section>

      <GroupedList.Section header="AI grader’s verdict">
        <p
          class={cn(
            'text-body after:bg-separator relative px-4 py-3 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden',
            !selected.summary && 'text-muted-foreground'
          )}
        >
          {selected.summary || 'No summary provided by the grader.'}
        </p>
        {#each selected.issues as issue, i (i)}
          <!-- Severity is a word and a glyph, not a dot colour alone; the detail (a hover
               title on desktop) is simply shown. The raw code stays in the dossier. -->
          {@const sev = SEVERITY[severityOf(issue.severity)]}
          <GroupedList.Row
            label={issueLabel(issue.code)}
            sublabel={issue.detail || undefined}
            value={sev.word}
            icon={sev.icon}
            iconClass={sev.tile}
          />
        {/each}
      </GroupedList.Section>

      <GroupedList.Section header="What the algorithm did">
        {#each algorithmRows(selected) as row (row.l)}
          <div
            class="after:bg-separator relative px-4 py-2.5 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
          >
            <div class="text-footnote text-muted-foreground">{row.l}</div>
            <div
              class={cn(
                'min-w-0 break-words',
                row.mono ? 'text-footnote font-mono break-all' : 'text-body'
              )}
            >
              {row.v}
            </div>
          </div>
        {/each}
      </GroupedList.Section>
    {/if}
  {/snippet}

  {#snippet compactDecisionBar()}
    {#if selected}
      <!-- Secondary dismiss action + primary resolving action. Copy dossier and View timeline stay
           in the nav bar's More, as on Tag review. At larger text sizes "Dismiss flag" falls back
           to its glyph and the primary label truncates (see InboxDecisionBar). -->
      <InboxDecisionBar label="Flagged track actions">
        <Button
          variant="ghost"
          class="text-body h-11 rounded-full px-3"
          busy={dismissing != null || reenriching != null}
          data-queue-focus="dismiss"
          onclick={() => void dismissFlag(selected)}
        >
          {#if dismissing === selected.songId}
            <Loader2 class="size-5 animate-spin" aria-hidden="true" />
          {:else}
            <CircleCheck class="hidden size-5 in-data-tight:block" aria-hidden="true" />
          {/if}
          <span class="in-data-tight:sr-only">Dismiss flag</span>
        </Button>
        {@render resolveAction(
          selected.songId,
          'text-headline ml-auto h-11 gap-1.5 rounded-full pr-4 pl-5 in-data-tight:min-w-0 in-data-tight:shrink',
          'size-5'
        )}
      </InboxDecisionBar>
    {/if}
  {/snippet}

  {#snippet desktopDetail()}
    {#if selected}
      <div class="border-separator flex items-start gap-3 border-b px-4 py-3 @min-[36rem]:px-6">
        <div class="min-w-0 flex-1">
          <div class="flex flex-wrap items-center gap-x-2.5 gap-y-0.5">
            <h2
              tabindex="-1"
              data-queue-detail-heading=""
              class="focus-visible:ring-ring rounded-sm text-sm font-semibold focus-visible:ring-2 focus-visible:outline-hidden"
            >
              AI flagged
            </h2>
            <span
              class="text-muted-foreground flex shrink-0 items-center gap-1.5 text-xs tabular-nums"
            >
              {@render verdictLine(selected)}
            </span>
          </div>
          <div class="text-muted-foreground truncate text-xs">
            {selected.title ?? selected.fileName}{selected.artist ? ` — ${selected.artist}` : ''}
          </div>
        </div>
      </div>

      <ScrollArea class="min-h-0 flex-1" data-mh-no-clearance="">
        <div class="space-y-4 px-4 py-4 @min-[36rem]:px-6">
          <!-- Verdict -->
          <div>
            <div class="flex items-baseline justify-between gap-2">
              <span class="text-foreground text-nav font-semibold">AI grader’s verdict</span>
              <span class="text-muted-foreground text-[0.71875rem]">
                Graded {formatDate(selected.gradedAtUtc)}
              </span>
            </div>
            <div class="mt-2">
              {#if selected.summary}
                <p class="text-foreground text-nav leading-relaxed">{selected.summary}</p>
              {:else}
                <p class="text-muted-foreground text-nav">No summary provided by the grader.</p>
              {/if}
              {#if selected.issues.length > 0}
                <Tooltip.Provider delayDuration={150}>
                  <div class="mt-3 flex flex-wrap gap-x-4 gap-y-1.5">
                    {#each selected.issues as issue, i (i)}
                      {@const sev = SEVERITY[severityOf(issue.severity)]}
                      {@const detailText = [issue.code, issue.detail].filter(Boolean).join(' — ')}
                      <Tooltip.Root>
                        <Tooltip.Trigger
                          type="button"
                          class="mh-target-min text-muted-foreground hover:text-foreground focus-visible:ring-ring gap-1.5 rounded-sm text-xs transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                        >
                          <sev.icon class="{sev.text} size-3.5" aria-hidden="true" />
                          {issueLabel(issue.code)}
                          <span class="text-muted-foreground-dim">{sev.word.toLowerCase()}</span>
                        </Tooltip.Trigger>
                        <Tooltip.Content side="top" align="start" class="max-w-sm text-left">
                          {detailText}
                        </Tooltip.Content>
                      </Tooltip.Root>
                    {/each}
                  </div>
                </Tooltip.Provider>
              {/if}
            </div>
          </div>

          <!-- What the algorithm did — plain definition list, spacing not borders. -->
          <div class="border-separator border-t pt-4">
            <div class="text-foreground text-nav font-semibold">What the algorithm did</div>
            <dl class="mt-3 space-y-3">
              {#each algorithmRows(selected) as row (row.l)}
                <div>
                  <dt class="text-muted-foreground text-nav-xs">{row.l}</dt>
                  <dd
                    class={cn(
                      'text-nav min-w-0 break-words',
                      row.mono && 'font-mono text-[0.71875rem]'
                    )}
                  >
                    {row.v}
                  </dd>
                </div>
              {/each}
            </dl>
          </div>
        </div>
      </ScrollArea>

      <!-- Action bar — last item in a full-height column, so it carries the mini player's
           clearance itself. -->
      <div
        class="border-separator bg-background flex flex-wrap items-center justify-end gap-2 border-t px-4 pt-3 pb-[calc(0.75rem_+_var(--mh-content-pad))] @min-[36rem]:px-6"
      >
        <InboxPreviewButton song={qualityRowToPlayerSong(selected)} size="default" />
        <Button
          variant="outline"
          onclick={() => void copySongDossierWithToast(selected.songId)}
          class="gap-1.5"
        >
          <Copy class="size-3.5" /> Copy dossier
        </Button>
        <Button variant="outline" href={timelineHref(selected.songId)} class="gap-1.5">
          <History class="size-3.5" /> View timeline
        </Button>
        <Button variant="outline" onclick={() => (editOpen = true)} class="gap-1.5">
          <Pencil class="size-3.5" /> Edit tags
        </Button>
        <Button
          variant="outline"
          busy={dismissing != null || reenriching != null}
          data-queue-focus="dismiss"
          onclick={() => void dismissFlag(selected)}
          class="gap-1.5"
        >
          {#if dismissing === selected.songId}
            <Loader2 class="size-3.5 animate-spin" />
          {:else}
            <CircleCheck class="size-3.5" />
          {/if}
          Dismiss flag
        </Button>
        {@render resolveAction(selected.songId, 'gap-1.5', 'size-3.5')}
      </div>
    {/if}
  {/snippet}
</InboxQueueShell>

{#if selected}
  <LazyOverlay
    active={editOpen}
    load={() => import('#lib/components/v2/EditTrackSheet.svelte')}
    onError={() => (editOpen = false)}
  >
    {#snippet children(EditTrackSheetView)}
      <EditTrackSheetView
        bind:open={editOpen}
        songId={selected.songId}
        initial={{
          title: selected.title,
          artist: selected.artist,
          album: selected.album,
          destinationPath: selected.destinationPathPreview,
          fileName: selected.fileName
        }}
        onsaved={(result) => {
          const metaUpdate = result.metadata;
          if (metaUpdate != null) {
            offenders = offenders.map((o) =>
              o.songId === metaUpdate.id
                ? {
                    ...o,
                    title: metaUpdate.title ?? o.title,
                    artist: metaUpdate.artist ?? o.artist,
                    album: metaUpdate.album ?? o.album
                  }
                : o
            );
          }
        }}
      />
    {/snippet}
  </LazyOverlay>
{/if}
