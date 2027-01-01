<script lang="ts">
  import { untrack } from 'svelte';
  import {
    Check,
    X,
    Loader2,
    RefreshCw,
    History,
    Copy,
    CheckCheck,
    SkipForward
  } from '@lucide/svelte';
  import { page } from '$app/state';
  import { canEditLibrary, isAdmin } from '#lib/auth/capabilities.ts';
  import { DYNAMIC_TYPE_CHANGE, dynamicTypeScale } from '#lib/dynamic-type.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { QueueFocus } from '#lib/hooks/queue-focus.svelte.ts';
  import type { ApiSong, EnrichmentDetail, ReviewQueueSong } from '#lib/api-client.ts';
  import { createKeyedAsyncCache } from '#lib/async-resource.svelte.ts';
  import {
    fetchReviewQueue,
    fetchEnrichmentDetail,
    submitManualReview,
    resetSongEnrichment,
    bulkApprove,
    coverUrlForSong
  } from '#lib/api-client.ts';
  import {
    reasonFor,
    candidatesFromDetail,
    buildDestinationPath,
    bestGuess,
    bannerFor,
    originalInfo,
    beforeAfterRows,
    EDITABLE_FIELDS,
    type ReviewCandidate,
    type EditableFieldKey
  } from '#lib/review-helpers.ts';
  import { formatFileSize } from '#lib/formatters.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import CandidateGrid from '#lib/components/review/CandidateGrid.svelte';
  import BeforeAfterView from '#lib/components/review/BeforeAfterView.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as Popover from '#lib/components/ui/popover/index.ts';
  import * as Tooltip from '#lib/components/ui/tooltip/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { canTriggerCharacterShortcut } from '#lib/keyboard.ts';
  import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { toast } from 'svelte-sonner';
  import { cn } from '#lib/utils.ts';
  import { TAG_REVIEW_DECIDED, type TagReviewDecidedDetail } from '#lib/webmcp/events.ts';
  import InboxDecisionBar from './InboxDecisionBar.svelte';
  import InboxPreviewButton from './InboxPreviewButton.svelte';
  import InboxQueueRow from './InboxQueueRow.svelte';
  import InboxQueueShell from './InboxQueueShell.svelte';
  import InboxQueueStates from './InboxQueueStates.svelte';
  import InboxTrackDetailMenu from './InboxTrackDetailMenu.svelte';
  import InboxVirtualList from './InboxVirtualList.svelte';
  import {
    flattenTagReviewGroups,
    inboxAlbumHeaderHeight,
    inboxRowHeight,
    type TagReviewVirtualItem
  } from './virtual-window';
  import { reviewSongToPlayerSong } from './inbox-preview';
  import { QueueSelection } from './queue-selection.svelte';
  import { publishQueueCount } from './queue-count.svelte';
  import { nextAfterDecision } from './queue-selection';
  import { copySongDossierWithToast } from './track-detail-actions';
  import { mergeSeededMetadata, type DirtyFields, type MetadataEdits } from './tag-review-edits.ts';
  import { radioGroup, radioTabIndex } from '#lib/components/review/radio-group.ts';

  // Reports its live remaining count up to the Inbox header (for the subtab pill).
  type Props = { oncount?: (n: number | null) => void };
  const { oncount }: Props = $props();
  // Ids for the album headers that name the queue list's groups.
  const listUid = $props.id();

  // Compact (below md, the IsMobile boundary) is a Mail-style push: the list, then a pushed
  // detail with a bottom decision toolbar. md+ keeps the 320px list pane beside the detail and
  // the keyboard triage.
  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  // A member has no files to look at, and a rejected song would stay waiting for somebody to retag its
  // file. For them "none of these" ends the review: the song keeps the names it has.
  const isMember = $derived(!isAdmin(page.data.user));
  // The demo can open every candidate, but the API refuses its decisions.
  const canDecide = $derived(canEditLibrary(page.data.user));
  const rejectLabel = $derived(isMember ? 'Keep as is' : 'Reject');

  type Decision = 'accept' | 'reject' | 'skip';

  // One status signal per row/header: a small coloured dot + sentence-case label — the word is
  // always there, so colour never carries the state alone. Amber/red are reserved for genuinely
  // actionable states; ambiguous/info stays neutral.
  const STATUS_DOT: Record<'warn' | 'info' | 'err' | 'ok', string> = {
    warn: 'bg-warning',
    info: 'bg-muted-foreground-dim',
    err: 'bg-destructive',
    ok: 'bg-primary'
  };

  let tracks = $state<ReviewQueueSong[]>([]);
  let editedMetadata = $state<Record<number, MetadataEdits>>({});
  let dirtyFields = $state<Record<number, DirtyFields>>({});
  let pickedKey = $state<Record<number, string>>({});
  let decisions = $state<Record<number, Decision>>({});

  const detailLoader = createKeyedAsyncCache<number, EnrichmentDetail>({
    fetcher: fetchEnrichmentDetail,
    fallbackError: "MusicHoarder couldn't load enrichment details for this track.",
    onSuccess(id, detail) {
      const cands = candidatesFromDetail(detail);
      const track = tracks.find((t) => t.id === id);
      if (track) {
        const seeded = seedFields(track, cands[0], detail);
        editedMetadata = {
          ...editedMetadata,
          [id]: mergeSeededMetadata(editedMetadata[id], dirtyFields[id], seeded)
        };
      }
      if (cands[0] && !pickedKey[id]) {
        pickedKey = { ...pickedKey, [id]: cands[0].key };
      }
    },
    onError(id) {
      if (!editedMetadata[id]) {
        const track = tracks.find((t) => t.id === id);
        if (track) {
          editedMetadata = { ...editedMetadata, [id]: seedFields(track, undefined, null) };
        }
      }
    }
  });

  let loading = $state(true);
  let actionLoading = $state(false);
  let error = $state<string | null>(null);

  // Bulk-approve: approves every NeedsReview row at/above the chosen confidence.
  let bulkOpen = $state(false);
  let bulkConfirming = false;
  let bulkThreshold = $state(0.9);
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
  const albumHeaderH = $derived(inboxAlbumHeaderHeight(compact, typeScale));
  const queueFocus = new QueueFocus({
    container: () => queueContainer,
    items: () => orderedIds
  });
  const BULK_THRESHOLDS = [0.95, 0.9, 0.85, 0.8, 0.75] as const;
  function countAtOrAbove(threshold: number): number {
    return tracks.filter((t) => t.matchConfidence != null && t.matchConfidence >= threshold).length;
  }
  const bulkAffectedCount = $derived(countAtOrAbove(bulkThreshold));

  // Accepted/rejected rows leave `tracks` entirely; skipped rows stay (in secondary text,
  // labelled) but no longer count as remaining work.
  const remainingCount = $derived(tracks.filter((t) => !decisions[t.id]).length);
  const skippedCount = $derived(tracks.length - remainingCount);
  const queueMeta = $derived(
    loading
      ? null
      : `${remainingCount.toLocaleString()} awaiting review` +
          (skippedCount > 0 ? ` · ${skippedCount} skipped` : '')
  );

  publishQueueCount({
    loading: () => loading,
    error: () => error,
    count: () => tracks.length,
    oncount: () => oncount
  });

  // Render-only grouping of the flat queue by album (artist + album), biggest group
  // first so the largest batches surface at the top. Pure $derived — writes no state.
  type AlbumGroup = { key: string; album: string; artist: string; items: ReviewQueueSong[] };
  const grouped = $derived.by<AlbumGroup[]>(() => {
    const map = new Map<string, AlbumGroup>();
    for (const t of tracks) {
      const artist = (t.albumArtist ?? t.artist ?? 'Unknown artist').trim();
      const album = (t.album ?? 'Unknown album').trim();
      const key = `${artist.toLowerCase()}::${album.toLowerCase()}`;
      const g = map.get(key) ?? { key, album, artist, items: [] };
      g.items.push(t);
      map.set(key, g);
    }
    return [...map.values()].sort((a, b) => b.items.length - a.items.length);
  });
  const flatItems = $derived(flattenTagReviewGroups(grouped));
  function itemHeightOf(item: TagReviewVirtualItem<ReviewQueueSong>): number {
    return item.kind === 'header' ? albumHeaderH : rowH;
  }
  // The order the list shows, which is the order "next", the chevrons and "3 of 57" follow.
  const orderedIds = $derived(grouped.flatMap((g) => g.items.map((t) => t.id)));

  // The selection lives in the URL (?song=): a push to the detail on a phone, a replace for
  // every desktop selection and every auto-advance. See QueueSelection.
  const selection = new QueueSelection({
    tab: 'review',
    param: 'song',
    ids: () => orderedIds,
    compact: () => compact,
    ready: () => !loading,
    // An AI-flagged track's "Open in review", or an old link, can name a track that is not
    // waiting here; the queue drops it, and says why.
    onmissing: () =>
      toast('That track isn’t awaiting review', {
        description: 'It was decided already, or it matched without needing a look.'
      })
  });
  const selectedId = $derived(selection.selectedId);
  const position = $derived(selection.position);
  const selectedTrack = $derived(tracks.find((t) => t.id === selectedId) ?? null);
  const selectedDetail = $derived(selectedTrack ? detailLoader.valueOf(selectedTrack.id) : null);
  const selectedDetailError = $derived(
    selectedTrack ? detailLoader.errorOf(selectedTrack.id) : null
  );
  const selectedDetailLoading = $derived(
    selectedTrack ? detailLoader.isLoading(selectedTrack.id) : false
  );
  const acceptBlocked = $derived(
    selectedTrack != null && selectedDetailLoading && !editedMetadata[selectedTrack.id]
  );
  const candidates = $derived(candidatesFromDetail(selectedDetail));

  async function loadQueue() {
    try {
      loading = true;
      error = null;
      tracks = await fetchReviewQueue();
      editedMetadata = {};
      dirtyFields = {};
      pickedKey = {};
      decisions = {};
      detailLoader.reset();
      // Prefetch just the first few rows so the detail pane feels instant; the rest
      // load lazily on selection (see the selectedId effect). Eagerly fetching every
      // row would fire one request per queue item — a fetch storm at scale.
      for (const id of orderedIds.slice(0, 5)) detailLoader.ensureLoaded(id);
    } catch (err) {
      error = err instanceof Error ? err.message : 'Failed to load review queue';
    } finally {
      loading = false;
    }
  }

  $effect(() => {
    void loadQueue();
  });

  // An agent decided a track through WebMCP (`#lib/webmcp`): it leaves the list as it would after
  // a decision made here, and the selection moves on if it was on screen.
  $effect(() => {
    const onDecided = (event: Event) => {
      const id = (event as CustomEvent<TagReviewDecidedDetail>).detail?.songId;
      if (typeof id !== 'number' || !tracks.some((t) => t.id === id)) return;
      if (selectedId === id) advanceAfter(id, true);
      tracks = tracks.filter((t) => t.id !== id);
    };
    window.addEventListener(TAG_REVIEW_DECIDED, onDecided);
    return () => window.removeEventListener(TAG_REVIEW_DECIDED, onDecided);
  });

  function seedFields(
    track: ApiSong,
    top: ReviewCandidate | undefined,
    detail: EnrichmentDetail | null
  ): MetadataEdits {
    const cur = detail?.current;
    return {
      title: top?.title ?? cur?.title ?? track.title ?? '',
      artist: top?.artist ?? cur?.artist ?? track.artist ?? '',
      album: top?.album ?? cur?.album ?? track.album ?? '',
      albumArtist: cur?.albumArtist ?? track.albumArtist ?? '',
      year:
        top?.year ||
        (cur?.year != null ? String(cur.year) : track.year != null ? String(track.year) : ''),
      trackNumber:
        cur?.trackNumber != null
          ? String(cur.trackNumber)
          : track.trackNumber != null
            ? String(track.trackNumber)
            : ''
    };
  }

  $effect(() => {
    const id = selectedId;
    if (id == null) return;
    detailLoader.ensureLoaded(id);
    // Prefetch the next track so advancing feels instant. Read the order via untrack
    // so this effect tracks only `selectedId` (not every queue mutation).
    untrack(() => {
      const next = position.next;
      if (next != null) detailLoader.ensureLoaded(next);
    });
  });

  // Keep the selected row mounted and scrolled into view for deep links (?song=), keyboard
  // navigation, and auto-advance across large virtualized queues.
  let initialScrolled = false;
  $effect(() => {
    const id = selectedId;
    const list = virtualList;
    const count = flatItems.length;
    if (id == null || !list || count === 0) return;
    untrack(() => {
      list.scrollToKey(id, { align: initialScrolled ? 'nearest' : 'center' });
      initialScrolled = true;
    });
  });

  function pickCandidate(c: ReviewCandidate) {
    const id = selectedTrack?.id;
    if (id == null) return;
    pickedKey = { ...pickedKey, [id]: c.key };
    editedMetadata = {
      ...editedMetadata,
      [id]: {
        ...editedMetadata[id],
        title: c.title,
        artist: c.artist,
        album: c.album,
        year: c.year
      }
    };
  }

  function setField(key: EditableFieldKey, value: string) {
    const track = selectedTrack;
    if (!track) return;
    const id = track.id;
    const base = editedMetadata[id] ?? seedFields(track, undefined, null);
    editedMetadata = { ...editedMetadata, [id]: { ...base, [key]: value } };
    dirtyFields = { ...dirtyFields, [id]: { ...dirtyFields[id], [key]: true } };
  }

  const finalValues = $derived<Record<string, string>>(
    selectedTrack ? { ...(editedMetadata[selectedTrack.id] ?? {}) } : {}
  );
  const beforeRows = $derived(beforeAfterRows(selectedDetail, selectedTrack));
  const banner = $derived(selectedTrack ? bannerFor(selectedTrack, selectedDetail) : null);
  const original = $derived(selectedTrack ? originalInfo(selectedTrack, selectedDetail) : null);
  const guess = $derived(
    selectedTrack ? bestGuess(selectedTrack, candidates, selectedDetail) : null
  );

  const destinationPath = $derived(
    selectedTrack ? buildDestinationPath(finalValues, selectedTrack.extension) : ''
  );
  const fromFolder = $derived(
    selectedTrack
      ? selectedTrack.sourcePath.slice(0, selectedTrack.sourcePath.lastIndexOf('/'))
      : ''
  );

  function fmtFromMeta(track: ApiSong): string {
    const parts: string[] = [];
    const fmt = (track.extension ?? '').replace(/^\./, '').toUpperCase();
    if (fmt) parts.push(track.bitRate ? `${fmt} ${track.bitRate}kbps` : fmt);
    parts.push(formatFileSize(track.fileSizeBytes));
    return parts.join(' · ');
  }
  function destFormat(track: ApiSong): string {
    const fmt = (track.extension ?? '').replace(/^\./, '').toUpperCase() || 'FLAC';
    return track.bitRate ? `${fmt} ${track.bitRate}kbps` : fmt;
  }

  function rowOriginal(track: ReviewQueueSong): {
    title: string;
    subtitle: string;
    titleFromFilename: boolean;
  } {
    const o = originalInfo(track, detailLoader.valueOf(track.id));
    const subtitle = o.subtitle || (o.titleFromFilename ? '' : o.fileName);
    return { title: o.title, subtitle, titleFromFilename: o.titleFromFilename };
  }

  function buildOverrides(id: number) {
    const edits = editedMetadata[id] ?? {};
    const dirty = dirtyFields[id] ?? {};
    const out: Record<string, string | number | boolean> = {};
    for (const f of EDITABLE_FIELDS) {
      const v = edits[f.key];
      if (v == null) continue;
      if (v.trim() === '') {
        // Emptied by hand means "write nothing here"; one that was empty all along says nothing.
        if (!dirty[f.key]) continue;
        if (f.key === 'year') out.clearYear = true;
        else if (f.key === 'trackNumber') out.clearTrackNumber = true;
        else out[f.key] = '';
        continue;
      }
      if (f.key === 'year' || f.key === 'trackNumber') {
        const n = parseInt(v, 10);
        if (Number.isFinite(n)) out[f.key] = n;
      } else {
        out[f.key] = v;
      }
    }
    return out;
  }

  // After a decision the queue moves on to the next undecided track after this one (a replace,
  // so Back still returns to the list). With none left, a phone goes back to the list and a
  // desktop shows the first remaining row.
  function advanceAfter(id: number, removed: boolean) {
    const next = nextAfterDecision(id, orderedIds, (c) => c !== id && !decisions[c]);
    if (next != null) {
      selection.select(next);
      virtualList?.scrollToKey(next);
    } else if (removed || compact) {
      selection.select(null);
    }
  }

  async function handleAccept() {
    const track = selectedTrack;
    if (!track || actionLoading || !canDecide) return;
    if (detailLoader.isLoading(track.id) && !editedMetadata[track.id]) return;
    queueFocus.capture({ itemKey: track.id });
    try {
      actionLoading = true;
      error = null;
      await submitManualReview(track.id, { decision: 'approve', ...buildOverrides(track.id) });
      decisions = { ...decisions, [track.id]: 'accept' };
      if (selectedId === track.id) advanceAfter(track.id, true);
      tracks = tracks.filter((t) => t.id !== track.id);
      void songsStore.loadSongs({ silent: true });
      const title = editedMetadata[track.id]?.title || track.title || track.fileName;
      // Ten seconds, not sonner's four: long enough to notice the wrong one went, read the
      // toast and reach it.
      toast.success(`Accepted “${title}”`, {
        duration: 10_000,
        action: { label: 'Undo', onClick: () => void undoAccept(track.id, title) }
      });
    } catch (err) {
      error = err instanceof Error ? err.message : 'Failed to accept track';
    } finally {
      actionLoading = false;
      await queueFocus.restore();
    }
  }

  // Undo is a forced reset with restore: it puts back the tags the approval overwrote (the approve
  // path snapshots them first), lifts the approval lock and re-queues matching. The track isn't put
  // back in the list here — its old candidates are gone — it returns once re-matching lands it in
  // NeedsReview again.
  async function undoAccept(songId: number, title: string) {
    try {
      await resetSongEnrichment(songId, true, true);
      void songsStore.loadSongs({ silent: true });
      toast.success(`Restored the original tags of “${title}”`, {
        description: 'Re-matching it now. It comes back here if it still needs review.'
      });
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Undo failed');
    }
  }

  async function handleReject() {
    const track = selectedTrack;
    if (!track || actionLoading || !canDecide) return;
    queueFocus.capture({ itemKey: track.id });
    try {
      actionLoading = true;
      error = null;
      await submitManualReview(track.id, { decision: isMember ? 'approve' : 'reject' });
      decisions = { ...decisions, [track.id]: 'reject' };
      if (selectedId === track.id) advanceAfter(track.id, true);
      tracks = tracks.filter((t) => t.id !== track.id);
      void songsStore.loadSongs({ silent: true });
      const title = track.title || track.fileName;
      toast.success(isMember ? `Kept “${title}” as it is` : `Rejected “${title}”`, {
        duration: 10_000,
        action: {
          label: 'Undo',
          onClick: () => void (isMember ? undoAccept(track.id, title) : undoReject(track.id, title))
        }
      });
    } catch (err) {
      error = err instanceof Error ? err.message : 'Failed to reject track';
    } finally {
      actionLoading = false;
      await queueFocus.restore();
    }
  }

  async function undoReject(songId: number, title: string) {
    try {
      await resetSongEnrichment(songId, true, false);
      void songsStore.loadSongs({ silent: true });
      toast.success(`Undid rejection of “${title}”`, {
        description: 'Re-matching it now. It comes back here if it still needs review.'
      });
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Undo failed');
    }
  }

  function handleSkip() {
    const track = selectedTrack;
    if (!track) return;
    decisions = { ...decisions, [track.id]: 'skip' };
    advanceAfter(track.id, false);
  }

  async function handleBulkApprove() {
    if (actionLoading) return;
    queueFocus.capture({ force: true });
    try {
      actionLoading = true;
      error = null;
      const res = await bulkApprove(bulkThreshold);
      bulkConfirming = true;
      bulkOpen = false;
      toast.success(
        `Approved ${res.approvedCount} track${res.approvedCount === 1 ? '' : 's'}` +
          (res.skippedCount > 0 ? ` · ${res.skippedCount} skipped` : '')
      );
      await loadQueue();
      void songsStore.loadSongs({ silent: true });
    } catch (err) {
      bulkConfirming = false;
      error = err instanceof Error ? err.message : 'Failed to bulk approve';
      toast.error(error);
    } finally {
      actionLoading = false;
      await queueFocus.restore();
    }
  }

  function selectAt(delta: number) {
    // Traverse only undecided rows (plus the current one, which may itself be
    // skipped) so arrow keys reflect actual remaining work.
    const pool = orderedIds.filter((id) => id === selectedId || !decisions[id]);
    if (pool.length === 0) return;
    const idx = pool.findIndex((id) => id === selectedId);
    const next = Math.max(0, Math.min(pool.length - 1, (idx < 0 ? 0 : idx) + delta));
    const nextId = pool[next];
    selection.select(nextId);
    virtualList?.scrollToKey(nextId);
  }

  // Keyboard (desktop): ⇧A accept · S skip · ⇧R reject · ←/→ nav. Ignore while typing.
  // Accept and Reject write to the library, so they take a deliberate Shift chord instead of a
  // bare letter a stray keypress can fire (both have an Undo toast). Skip only
  // moves the selection, so it stays a single key. A phone has the decision toolbar instead.
  //
  // The shortcuts belong to the queue, so they stand down whenever something else has the
  // keyboard: a modal (Bulk approve, any dialog), an open menu (the account menu's arrow keys),
  // a radio group or listbox that uses the arrows itself, or a handler that already took the key.
  const KEY_OWNERS =
    '[role="dialog"],[role="alertdialog"],[role="menu"],[role="listbox"],[role="radiogroup"]';
  function onKeydown(e: KeyboardEvent) {
    if (compact || e.defaultPrevented || bulkOpen) return;
    const el = e.target as HTMLElement | null;
    if (
      el &&
      (el.tagName === 'INPUT' ||
        el.tagName === 'TEXTAREA' ||
        el.tagName === 'SELECT' ||
        el.isContentEditable ||
        el.closest?.(KEY_OWNERS))
    )
      return;
    // A modal or menu that is open but does not hold focus (focus left on the page behind it).
    if (
      document.querySelector(
        '[role="dialog"][data-state="open"],[role="alertdialog"][data-state="open"],[role="menu"][data-state="open"]'
      )
    )
      return;
    if (e.metaKey || e.ctrlKey || e.altKey) return;
    switch (e.key.toLowerCase()) {
      case 'a':
        if (!e.shiftKey || !canTriggerCharacterShortcut(e)) return;
        e.preventDefault();
        void handleAccept();
        break;
      case 's':
        if (e.shiftKey || !canTriggerCharacterShortcut(e)) return;
        e.preventDefault();
        handleSkip();
        break;
      case 'r':
        if (!e.shiftKey || !canTriggerCharacterShortcut(e)) return;
        e.preventDefault();
        void handleReject();
        break;
      case 'arrowdown':
      case 'arrowright':
        e.preventDefault();
        selectAt(1);
        break;
      case 'arrowup':
      case 'arrowleft':
        e.preventDefault();
        selectAt(-1);
        break;
    }
  }
</script>

<svelte:window onkeydown={onKeydown} />

<!-- ── Pieces shared by both widths ───────────────────────────────────────────────── -->

{#snippet statusDot(tone: 'warn' | 'info' | 'err' | 'ok')}
  <span
    class={cn('size-2 shrink-0 rounded-full md:size-1.5', STATUS_DOT[tone])}
    aria-hidden="true"
  ></span>
{/snippet}

{#snippet queueList(openRow: (event: MouseEvent, id: number) => void)}
  <InboxVirtualList
    bind:this={virtualList}
    items={flatItems}
    getKey={(item) => item.key}
    itemHeight={itemHeightOf}
    scrollEl={listScroller}
    listLabel="Tracks awaiting review"
    stickyHeaderHeight={albumHeaderH}
  >
    {#snippet stickyHeader(activeItem)}
      <!-- Sticky active album header: mirrors the current group at the top of the scroller
           without duplicating height (negative bottom margin overlays the in-list header slot). -->
      <div
        aria-hidden="true"
        data-sticky-album-header=""
        style="height: {albumHeaderH}px; margin-bottom: -{albumHeaderH}px;"
        class="bg-background md:bg-surface-sunken text-footnote md:text-nav-xs sticky top-[var(--mh-navbar-h,0px)] z-10 flex items-baseline gap-2 px-4 pt-4 pb-1 md:top-0 md:px-2.5 md:pt-1.5 md:pb-1.5 md:leading-4"
      >
        <div class="min-w-0 flex-1 truncate">
          <span class="font-semibold">{activeItem.album}</span>
          <span class="text-muted-foreground">· {activeItem.artist}</span>
        </div>
        <span class="text-muted-foreground shrink-0 tabular-nums">{activeItem.count}</span>
      </div>
    {/snippet}

    {#snippet row(item, _index, top, height)}
      {#if item.kind === 'header'}
        <!-- A labelled group, not a <section>: a named section is a region landmark, and ten albums
             of them crowded VoiceOver's Landmarks rotor. -->
        <div
          role="group"
          aria-labelledby="{listUid}-album-{item.groupIndex}"
          style="top: {top}px; height: {height}px;"
          class="bg-background md:bg-surface-sunken text-footnote md:text-nav-xs absolute inset-x-0 flex items-baseline gap-2 px-4 pt-4 pb-1 md:px-2.5 md:pt-1.5 md:pb-1.5 md:leading-4"
        >
          <div id="{listUid}-album-{item.groupIndex}" class="min-w-0 flex-1 truncate">
            <span class="font-semibold">{item.album}</span>
            <span class="text-muted-foreground">· {item.artist}</span>
          </div>
          <span class="text-muted-foreground shrink-0 tabular-nums">{item.count}</span>
        </div>
      {:else}
        {@const track = item.track}
        {@const r = reasonFor(track)}
        {@const info = rowOriginal(track)}
        {@const decided = decisions[track.id] != null}
        <div
          role="listitem"
          aria-setsize={orderedIds.length}
          aria-posinset={item.trackIndex + 1}
          style="top: {top}px; height: {height}px;"
          class="absolute inset-x-0 md:pb-0.5"
        >
          <InboxQueueRow
            href={selection.href(track.id)}
            onclick={(e) => openRow(e, track.id)}
            selected={selectedId === track.id}
            {compact}
            eager
            virtual
            lastInGroup={item.isLastInGroup}
            cover={{
              artist: track.artist ?? 'Unknown',
              title: info.title,
              url: coverUrlForSong(track)
            }}
            title={info.title}
            titleMono={info.titleFromFilename}
            muted={decided}
          >
            {#snippet detail()}
              {@render statusDot(decided ? 'info' : r.tint)}
              <span class="min-w-0 truncate">
                {decided ? 'Skipped' : r.label}<span class="md:hidden">
                  {info.subtitle ? ` · ${info.subtitle}` : ''}
                </span>
              </span>
            {/snippet}
          </InboxQueueRow>
        </div>
      {/if}
    {/snippet}
  </InboxVirtualList>
{/snippet}

{#snippet listMore()}
  <DropdownMenu.Item
    disabled={actionLoading || tracks.length === 0 || !canDecide}
    onSelect={() => (bulkOpen = true)}
  >
    <CheckCheck /> Bulk approve…
  </DropdownMenu.Item>
  <DropdownMenu.Item onSelect={() => void loadQueue()}><RefreshCw /> Refresh</DropdownMenu.Item>
{/snippet}

{#snippet desktopActions()}
  <Button
    variant="outline"
    size="sm"
    class="h-8 gap-1.5 px-2.5"
    disabled={tracks.length === 0 || !canDecide}
    busy={actionLoading}
    onclick={() => (bulkOpen = true)}
  >
    <CheckCheck class="size-4" />
    <span class="text-nav-sm">Bulk approve…</span>
  </Button>
  <Button
    variant="ghost"
    size="icon"
    aria-label="Refresh review queue"
    title="Refresh"
    data-queue-fallback=""
    onclick={() => void loadQueue()}
  >
    <RefreshCw />
  </Button>
{/snippet}

{#snippet detailMore()}
  {#if selectedTrack}
    <InboxTrackDetailMenu songId={selectedTrack.id} showsDossier={!isMember} />
  {/if}
{/snippet}

{#snippet queueStates()}
  {#if loading}
    <InboxQueueStates state="loading" label="Loading review queue…" {compact} />
  {:else if error && tracks.length === 0}
    <InboxQueueStates state="error" message={error} onretry={loadQueue} />
  {:else}
    <InboxQueueStates state="empty" icon={Check} title="Nothing needs review">
      Every track either matched with enough confidence or has already been decided.
    </InboxQueueStates>
  {/if}
{/snippet}

{#snippet errorNote()}
  {#if error}
    <div
      role="alert"
      class="bg-destructive/10 text-destructive-text text-subheadline flex items-center gap-2 rounded-xl py-1.5 pr-1.5 pl-4 md:rounded-lg md:text-sm"
    >
      <span class="min-w-0 flex-1">{error}</span>
      <Button
        variant="ghost"
        class="text-destructive-text h-11 shrink-0 rounded-full md:h-7"
        onclick={() => (error = null)}
      >
        Dismiss
      </Button>
    </div>
  {/if}
{/snippet}

<InboxQueueShell
  bind:queueContainer
  bind:listScroller
  {compact}
  {loading}
  hasSelection={selectedTrack != null && banner != null && original != null && guess != null}
  {selection}
  title="Tag review"
  meta={queueMeta}
  listLabel="Tracks awaiting review"
  prevLabel="Previous track"
  nextLabel="Next track"
  showCompactStates={loading || tracks.length === 0}
  showDesktopStates={!loading && tracks.length === 0}
  compactListClass="[--mh-subheader-h:calc(20px_+_1.125rem_*_var(--mh-dt,1))]"
  desktopListClass="[--mh-subheader-h:28px]"
  desktopListInnerClass="px-1.5 pb-1.5"
  {queueList}
  {queueStates}
  compactListMore={listMore}
  desktopActions={tracks.length > 0 ? desktopActions : undefined}
  {detailMore}
>
  {#snippet compactListBanner()}
    {#if error}
      <div class="px-4 pb-2">{@render errorNote()}</div>
    {/if}
  {/snippet}

  {#snippet compactDetail()}
    {#if selectedTrack && banner && original && guess}
      <GroupedList.Section>
        <div class="flex items-center gap-3 px-4 py-3">
          <Cover
            artist={original.subtitle || 'Unknown'}
            title={original.title}
            coverUrl={coverUrlForSong(selectedTrack)}
            size={60}
            corner={6}
            dprCap={3}
          />
          <div class="min-w-0 flex-1">
            <h2
              tabindex="-1"
              data-queue-detail-heading=""
              class={cn(
                'text-headline focus-visible:ring-ring line-clamp-2 rounded-sm break-words focus-visible:ring-2 focus-visible:outline-hidden',
                original.titleFromFilename && 'font-mono'
              )}
            >
              {original.title}
            </h2>
            {#if original.subtitle}
              <p class="text-subheadline text-muted-foreground truncate">
                {original.subtitle}
              </p>
            {/if}
            <p class="text-subheadline mt-0.5 flex items-center gap-1.5">
              {@render statusDot(banner.tone)}
              {banner.title}
            </p>
          </div>
          <InboxPreviewButton song={reviewSongToPlayerSong(selectedTrack)} compact />
        </div>
        {#snippet footer()}
          <!-- The status explanation is a hover title on desktop; a finger never hovers,
                 so here it is simply said. -->
          <p>{banner.body}</p>
          {#if guess.title && guess.title !== original.title}
            <p class="mt-1">
              Best guess: <span class="text-foreground">{guess.title}</span>{guess.subtitle
                ? ' · ' + guess.subtitle
                : ''}
            </p>
          {/if}
          {#if !isMember}
            <p class="mt-1 font-mono break-all">{original.fileName}</p>
          {/if}
        {/snippet}
      </GroupedList.Section>

      {#if error}
        <div class="mx-4">{@render errorNote()}</div>
      {/if}

      <GroupedList.Section
        header="Candidates"
        footer={
          canDecide
            ? 'Pick a provider’s answer, or edit the tags below.'
            : 'Look at every provider’s answer. The demo is read-only, so it cannot save a choice.'
        }
      >
        <CandidateGrid
          layout="rows"
          {candidates}
          pickedKey={pickedKey[selectedTrack.id] ?? null}
          loading={selectedDetailLoading}
          error={selectedDetailError}
          onretry={() => detailLoader.retry(selectedTrack.id)}
          onpick={pickCandidate}
        />
      </GroupedList.Section>

      <BeforeAfterView
        rows={beforeRows}
        values={finalValues}
        {fromFolder}
        fileName={selectedTrack.fileName}
        fromMeta={fmtFromMeta(selectedTrack)}
        {destinationPath}
        destFormat={destFormat(selectedTrack)}
        onset={setField}
        oncopy={setField}
        showsFile={!isMember}
      />
    {/if}
  {/snippet}

  {#snippet compactDecisionBar()}
    <!-- At larger text sizes the secondary actions fall back to glyphs (their words stay for
         VoiceOver) — see InboxDecisionBar. -->
    <InboxDecisionBar label="Review decision">
      <Button
        variant="ghost"
        class={cn(
          'text-body h-11 rounded-full px-4 in-data-tight:px-3',
          !isMember && 'text-destructive-text hover:text-destructive-text'
        )}
        onclick={handleReject}
        disabled={!canDecide}
        busy={actionLoading}
        data-queue-focus="reject"
      >
        <X class="hidden size-5 in-data-tight:block" aria-hidden="true" />
        <span class="in-data-tight:sr-only">{rejectLabel}</span>
      </Button>
      <Button
        variant="ghost"
        class="text-body h-11 rounded-full px-4 in-data-tight:px-3"
        onclick={handleSkip}
        busy={actionLoading}
        data-queue-focus="skip"
      >
        <SkipForward class="hidden size-5 in-data-tight:block" aria-hidden="true" />
        <span class="in-data-tight:sr-only">Skip</span>
      </Button>
      <Button
        class="text-headline ml-auto h-11 gap-1.5 rounded-full px-5 in-data-tight:min-w-0 in-data-tight:shrink"
        onclick={handleAccept}
        disabled={acceptBlocked || !canDecide}
        busy={actionLoading}
        data-queue-focus="accept"
      >
        {#if actionLoading}
          <Loader2 class="size-5 animate-spin" />
        {:else}
          <Check class="size-5" strokeWidth={2.5} />
        {/if}
        <span class="truncate">Accept</span>
      </Button>
    </InboxDecisionBar>
  {/snippet}

  {#snippet desktopDetail()}
    {#if selectedTrack && banner && original && guess}
      <!-- Header — status is a small inline dot + label beside the title, not a banner. -->
      <div
        class="border-separator flex flex-wrap items-start gap-x-4 gap-y-3 border-b px-4 py-4 @min-[36rem]:px-6"
      >
        <Cover
          artist={original.subtitle || 'Unknown'}
          title={original.title}
          coverUrl={coverUrlForSong(selectedTrack)}
          size={52}
          corner={8}
        />
        <div class="min-w-0 flex-1">
          <div class="text-muted-foreground text-nav-xs">Original file</div>
          <div class="flex min-w-0 flex-wrap items-center gap-x-2.5 gap-y-0.5">
            <h2
              tabindex="-1"
              data-queue-detail-heading=""
              class={cn(
                'focus-visible:ring-ring my-0.5 max-w-full min-w-0 truncate rounded-sm text-xl font-semibold tracking-tight focus-visible:ring-2 focus-visible:outline-hidden',
                original.titleFromFilename && 'font-mono text-base'
              )}
            >
              {original.title}
            </h2>
            <Tooltip.Provider delayDuration={150}>
              <Tooltip.Root>
                <Tooltip.Trigger
                  type="button"
                  class="mh-target-min text-muted-foreground hover:text-foreground focus-visible:ring-ring shrink-0 gap-1.5 rounded-sm text-xs transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                >
                  {@render statusDot(banner.tone)}
                  {banner.title}
                </Tooltip.Trigger>
                <Tooltip.Content side="bottom" align="start" class="max-w-sm text-left">
                  {banner.body}
                </Tooltip.Content>
              </Tooltip.Root>
            </Tooltip.Provider>
          </div>
          {#if original.subtitle}
            <div class="text-muted-foreground text-nav-sm truncate">
              {original.subtitle}
            </div>
          {/if}
          {#if !isMember}
            <div class="text-muted-foreground-dim text-nav-xs truncate font-mono">
              {original.fileName}
            </div>
          {/if}
          {#if guess.title && guess.title !== original.title}
            <div class="text-muted-foreground mt-1.5 truncate text-xs">
              Best guess: <span class="text-foreground">{guess.title}</span>{guess.subtitle
                ? ' · ' + guess.subtitle
                : ''}
            </div>
          {/if}
        </div>
        <div class="flex w-full flex-wrap items-center gap-2 @min-[36rem]:w-auto">
          <InboxPreviewButton song={reviewSongToPlayerSong(selectedTrack)} />
          {#if !isMember}
            <Button
              variant="outline"
              size="sm"
              class="gap-1.5"
              onclick={() => void copySongDossierWithToast(selectedTrack.id)}
            >
              <Copy class="size-3.5" /> Copy dossier
            </Button>
          {/if}
          <Button variant="outline" size="sm" class="gap-1.5" href={`/track/${selectedTrack.id}`}>
            <History class="size-3.5" /> View timeline
          </Button>
        </div>
      </div>

      {#if error}
        <div class="mx-4 mt-3 @min-[36rem]:mx-6">{@render errorNote()}</div>
      {/if}

      <!-- Scrollable body: candidates + before/after diff -->
      <ScrollArea class="min-h-0 flex-1" data-mh-no-clearance="">
        <div class="space-y-4 px-4 py-4 @min-[36rem]:px-6">
          <div class="flex items-baseline gap-2">
            <span class="text-foreground text-nav font-semibold">Candidates</span>
            <span class="text-muted-foreground text-[0.71875rem]">
              Pick a provider's answer, or override fields below.
            </span>
          </div>
          <CandidateGrid
            {candidates}
            pickedKey={pickedKey[selectedTrack.id] ?? null}
            loading={selectedDetailLoading}
            error={selectedDetailError}
            onretry={() => detailLoader.retry(selectedTrack.id)}
            onpick={pickCandidate}
          />

          <div class="flex items-baseline gap-2 pt-1">
            <span class="text-foreground text-nav font-semibold">Tags to write</span>
            <span class="text-muted-foreground text-[0.71875rem]">
              Embedded tags → what we'll write.
            </span>
          </div>
          <!-- A narrow pane gets the grouped form; on this white pane its cells take the fill
             the path cards use, or the group would not show. -->
          <BeforeAfterView
            rows={beforeRows}
            values={finalValues}
            {fromFolder}
            fileName={selectedTrack.fileName}
            fromMeta={fmtFromMeta(selectedTrack)}
            {destinationPath}
            destFormat={destFormat(selectedTrack)}
            onset={setField}
            oncopy={setField}
            cellClass="bg-muted"
            showsFile={!isMember}
          />
        </div>
      </ScrollArea>

      <!-- Action bar — keyboard shortcuts live in a "?" popover with an inline toggle for
           single-key shortcuts. It is the last thing in a full-height column, so it carries
           the mini player's clearance (--mh-content-pad, 88px on desktop while the player
           shows) as its own bottom padding. -->
      <div
        class="border-separator bg-background flex flex-wrap items-center gap-x-3 gap-y-2 border-t px-4 pt-3 pb-[calc(0.75rem_+_var(--mh-content-pad))] @min-[36rem]:px-6"
      >
        <div class="flex items-center">
          <Popover.Root>
            <Popover.Trigger>
              {#snippet child({ props })}
                <Button
                  {...props}
                  variant="bordered"
                  size="icon-sm"
                  class="text-muted-foreground hover:bg-accent hover:text-foreground rounded-full text-[0.75rem]"
                  aria-label="Keyboard shortcuts"
                >
                  ?
                </Button>
              {/snippet}
            </Popover.Trigger>
            <Popover.Content
              side="top"
              align="start"
              sideOffset={8}
              aria-label="Keyboard shortcuts"
              class="w-64 p-3 text-xs"
            >
              <p class="text-foreground mb-2 font-medium">Keyboard shortcuts</p>
              <dl class="space-y-1.5">
                {#each
                  [
                    ['Accept', '⇧A'],
                    ['Skip', 'S'],
                    [rejectLabel, '⇧R']
                  ] as [label, key] (key)
                }
                  <div
                    class={cn(
                      'flex items-center justify-between gap-3',
                      !shortcutPrefs.enabled && 'text-muted-foreground-dim line-through'
                    )}
                  >
                    <dt>{label}</dt>
                    <dd class="font-mono">{key}</dd>
                  </div>
                {/each}
                <div class="flex items-center justify-between gap-3">
                  <dt>Navigate queue</dt>
                  <dd class="font-mono">← →</dd>
                </div>
              </dl>
              <label
                class="border-separator mt-3 flex cursor-pointer items-center justify-between gap-3 border-t pt-2.5 select-none"
              >
                <span class="text-foreground font-medium">Single-key shortcuts</span>
                <Switch
                  size="sm"
                  bind:checked={() => shortcutPrefs.enabled, (v) => shortcutPrefs.setEnabled(v)}
                  aria-label="Single-key shortcuts"
                />
              </label>
            </Popover.Content>
          </Popover.Root>
        </div>
        {#if !canDecide}
          <p class="text-muted-foreground text-xs">
            The demo is read-only, so it cannot save a choice.
          </p>
        {/if}
        <!-- The phone's order and words: the destructive action first, the prominent one
             last. -->
        <div class="ml-auto flex flex-wrap items-center justify-end gap-2">
          <Button
            variant="outline"
            onclick={handleReject}
            disabled={!canDecide}
            busy={actionLoading}
            data-queue-focus="reject"
            class={cn('gap-1.5', !isMember && 'text-destructive-text hover:text-destructive-text')}
          >
            {#if actionLoading}
              <Loader2 class="size-3.5 animate-spin" />
            {:else}
              <X class="size-3.5" />
            {/if}
            {rejectLabel}
          </Button>
          <Button
            variant="outline"
            onclick={handleSkip}
            busy={actionLoading}
            data-queue-focus="skip"
          >
            Skip
          </Button>
          <Button
            onclick={handleAccept}
            disabled={acceptBlocked || !canDecide}
            busy={actionLoading}
            data-queue-focus="accept"
            class="gap-1.5"
          >
            {#if actionLoading}
              <Loader2 class="size-3.5 animate-spin" />
            {:else}
              <Check class="size-3.5" strokeWidth={2} />
            {/if}
            Accept
          </Button>
        </div>
      </div>
    {/if}
  {/snippet}
</InboxQueueShell>

<!-- Bulk approve: a choice with consequences, so a sheet with the thresholds as rows (each with
     its live count) and the confirming action trailing — not an alert with chips. A centred
     dialog on desktop, the same content. -->
<BottomSheet.Root
  bind:open={bulkOpen}
  onCloseAutoFocus={(e) => {
    if (!bulkConfirming) return;
    bulkConfirming = false;
    e.preventDefault();
  }}
  title="Bulk approve"
  description="Approves every track whose top match is at or above the chosen confidence, applying its winning candidate. This writes to the library and can’t be undone in bulk."
>
  {#snippet leading()}
    <BottomSheet.Action busy={actionLoading} onclick={() => (bulkOpen = false)}>
      Cancel
    </BottomSheet.Action>
  {/snippet}
  {#snippet trailing()}
    <BottomSheet.Action
      prominent
      disabled={bulkAffectedCount === 0}
      busy={actionLoading}
      onclick={() => void handleBulkApprove()}
    >
      {#if actionLoading}<Loader2 class="size-4 animate-spin" />{/if}
      Approve {bulkAffectedCount}
    </BottomSheet.Action>
  {/snippet}
  <GroupedList.Section
    header="Minimum match confidence"
    footer="Approves {bulkAffectedCount} of {tracks.length} tracks at ≥{Math.round(
      bulkThreshold * 100
    )}% confidence."
  >
    <!-- One threshold at a time: a radio group, not toggle buttons. -->
    <div role="radiogroup" aria-label="Minimum match confidence" use:radioGroup>
      {#each BULK_THRESHOLDS as t, ti (t)}
        {@const chosen = bulkThreshold === t}
        {@const n = countAtOrAbove(t)}
        <GroupedList.Row
          onclick={() => (bulkThreshold = t)}
          role="radio"
          aria-checked={chosen}
          tabindex={radioTabIndex(
            ti,
            BULK_THRESHOLDS.indexOf(bulkThreshold as (typeof BULK_THRESHOLDS)[number])
          )}
          label="{Math.round(t * 100)}% or higher"
          value="{n} track{n === 1 ? '' : 's'}"
        >
          {#snippet trailing()}
            <Check
              class={cn('text-primary size-5', !chosen && 'invisible')}
              strokeWidth={2.5}
              aria-hidden="true"
            />
          {/snippet}
        </GroupedList.Row>
      {/each}
    </div>
  </GroupedList.Section>
</BottomSheet.Root>
