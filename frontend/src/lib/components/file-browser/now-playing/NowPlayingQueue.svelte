<script lang="ts">
  import { ListMusic, ListPlus, Menu, Repeat, Repeat1 } from '@lucide/svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { swipeRow } from '#lib/actions/swipe-row.ts';
  import {
    activeMenuContainer,
    captureFocusHandoff,
    captureListRemovalHandoff
  } from '#lib/focus-handoff.ts';
  import { createDragReorder } from '#lib/hooks/drag-reorder.svelte.ts';
  import { REMOVE_FROM_QUEUE_ICON } from '#lib/queue/queue-actions.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import { scheduleUndoableToast } from '#lib/undo-toast.ts';
  import { cn } from '#lib/utils.ts';
  import { watchNearViewport } from '#lib/viewport-fill.ts';
  import { createViewportBuildState } from '#lib/viewport-fill.svelte.ts';
  import { untrack } from 'svelte';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { panelGlass } from '#lib/glass/surfaces.ts';
  import QueueRowMenu from './QueueRowMenu.svelte';
  import {
    formatQueueClearAnnouncement,
    formatQueueMoveAnnouncement,
    formatQueueRemoveAnnouncement,
    formatQueueRestoreAnnouncement,
    hasSaveableQueueSong
  } from './queue-row-actions.ts';

  /**
   * Now Playing's Queue mode: the song playing, then what follows it — the songs added by hand
   * ("Next in queue", which play first and can be cleared) and the rest of the list ("Up next").
   *
   * Tap a row to play it now (the ones it skips stay behind it, for Previous). Drag a row by its
   * handle to move it within its section; the handle also takes ↑/↓ from a keyboard. Swipe a row
   * left to take it out — with a pointer that is the ✕ the row shows on hover, which a screen
   * reader always finds.
   *
   * The queue can be the whole library, so only the head of the list is drawn: everything added by
   * hand and the next {@link LIST_ROWS} of the list; Show more draws that many again.
   */

  type Props = {
    /** At lg the queue is the right column; on a phone it is the middle of the player. */
    wide?: boolean;
    /** Opens the Save queue as playlist sheet when offered by the host. */
    onSaveAsPlaylist?: () => void;
  };
  const { wide = false, onSaveAsPlaylist }: Props = $props();

  const LIST_ROWS = 100;
  let listRows = $state(LIST_ROWS);

  const current = $derived(playerStore.currentSong);
  const upNextLength = $derived(playerStore.upNextLength);
  const repeat = $derived(playerStore.repeat);
  const repeatLoopLength = $derived(playerStore.repeatLoopLength);
  const addedFrom = $derived(playerStore.upNextAddedFrom);
  const addedEnd = $derived(addedFrom + playerStore.upNextAdded);
  const editable = $derived(playerStore.queueEditable);
  const online = $derived(offlineStore.canMutate);
  const canSaveAsPlaylist = $derived(
    Boolean(onSaveAsPlaylist) &&
      online &&
      editable &&
      hasSaveableQueueSong(current, () => playerStore.upNext)
  );
  const shown = $derived(Math.min(upNextLength, Math.max(addedEnd, 0) + listRows));
  const shownLoop = $derived(
    upNextLength > shown
      ? 0
      : Math.min(repeatLoopLength, Math.max(0, Math.max(addedEnd, 0) + listRows - upNextLength))
  );
  const upNext = $derived(playerStore.upNextSlice(shown));
  const repeatLoop = $derived(playerStore.repeatLoopSlice(shownLoop));
  const showEmptyState = $derived(
    upNextLength === 0 && !(current && (repeat === 'all' || repeat === 'one'))
  );

  type Section = { kind: 'added' | 'list'; start: number; end: number };
  /**
   * Runs of the upcoming songs, in order. Normally "Next in queue" then "Up next"; a Previous that
   * stepped back past the added songs leaves the song it came from in front of them, as a short
   * "Up next" of its own — said as it is, rather than hidden.
   */
  const sections = $derived.by(() => {
    const out: Section[] = [];
    const push = (kind: Section['kind'], start: number, end: number) => {
      const e = Math.min(end, shown);
      if (e > start) out.push({ kind, start, end: e });
    };
    if (addedEnd > addedFrom) {
      push('list', 0, addedFrom);
      push('added', addedFrom, addedEnd);
      push('list', addedEnd, upNextLength);
    } else {
      push('list', 0, upNextLength);
    }
    return out;
  });

  /**
   * Stable row keys while the queue changes under them: a song's id and which copy of it this is
   * (a song can be queued twice), so moving or removing one row does not rebuild the others.
   */
  const keys = $derived.by(() => {
    const seen = new Map<number, number>();
    return upNext.map((song) => {
      const n = seen.get(song.id) ?? 0;
      seen.set(song.id, n + 1);
      return `${song.id}:${n}`;
    });
  });

  const loopKeys = $derived.by(() => {
    const seen = new Map<number, number>();
    return repeatLoop.map((song) => {
      const n = seen.get(song.id) ?? 0;
      seen.set(song.id, n + 1);
      return `loop:${song.id}:${n}`;
    });
  });

  const allKeys = $derived([...keys, ...loopKeys]);

  // Rows are built where someone can see them: a screenful on the first frame, then each one that
  // comes within two screens of the view (`#lib/viewport-fill.ts`). Opening the queue built all of
  // up to a hundred rows in one frame before anything moved.
  const FIRST_FILL = 16;
  let listEl = $state<HTMLElement | null>(null);
  let emptyStateEl = $state<HTMLElement | null>(null);
  let nowPlayingHeadingEl = $state<HTMLHeadingElement | null>(null);
  const buildState = createViewportBuildState();
  buildState.sync(
    untrack(() => allKeys),
    FIRST_FILL,
    (key) => key
  );
  $effect(() => {
    const list = listEl;
    const rowKeys = allKeys;
    untrack(() => buildState.sync(rowKeys, FIRST_FILL, (key) => key));
    if (!list) return;
    const watcher = watchNearViewport(list, {
      attribute: 'data-queue-key',
      isBuilt: (key) => buildState.peekBuilt(key),
      onnear: (near) => buildState.markBuilt(near)
    });
    return () => watcher.destroy();
  });

  // ── Reorder by dragging the handle ─────────────────────────────────────────
  let scroller = $state<HTMLElement | null>(null);
  const reorder = createDragReorder({
    getScroller: () => scroller,
    onCommit: (from, to) => playerStore.moveInQueue(from, to)
  });
  $effect(() => () => reorder.destroy());

  // ── Keyboard & menu reorder, announced ─────────────────────────────────────
  let announcement = $state('');

  function moveRow(
    from: number,
    to: number,
    section: Section,
    song: PlayerSong,
    focusAttr: 'data-queue-handle' | 'data-queue-menu'
  ) {
    if (!editable || to < section.start || to >= section.end || to === from) return;
    playerStore.moveInQueue(from, to);
    announcement = formatQueueMoveAnnouncement(song.title, to, section);
    // Keep focus on the moved song's control, which is now at another row index.
    requestAnimationFrame(() => {
      scroller?.querySelector<HTMLElement>(`[${focusAttr}="${to}"]`)?.focus();
    });
  }

  function onHandleKeydown(e: KeyboardEvent, pos: number, section: Section, song: PlayerSong) {
    if (!editable) return;
    const step = e.key === 'ArrowUp' ? -1 : e.key === 'ArrowDown' ? 1 : 0;
    if (step === 0) return;
    e.preventDefault();
    moveRow(pos, pos + step, section, song, 'data-queue-handle');
  }

  function remove(pos: number, song: PlayerSong) {
    const handoff = captureListRemovalHandoff({
      containers: [listEl, activeMenuContainer()],
      keys: upNext.map((_, i) => i),
      removedIndex: pos,
      resolveItem: (idx) => {
        const targetPos = idx > pos ? idx - 1 : idx;
        return (
          scroller?.querySelector<HTMLElement>(`[data-queue-menu="${targetPos}"]`) ??
          scroller?.querySelector<HTMLElement>(`[data-queue-handle="${targetPos}"]`)
        );
      },
      fallbacks: [() => emptyStateEl, () => nowPlayingHeadingEl]
    });
    const removed = playerStore.removeFromQueue(pos);
    if (!removed) return;
    announcement = formatQueueRemoveAnnouncement(song.title);
    scheduleUndoableToast({
      message: 'Removed from queue',
      description: song.title,
      onUndo: () => {
        if (playerStore.restoreRemovedFromQueue(removed)) {
          announcement = formatQueueRestoreAnnouncement(1);
        }
      }
    });
    void handoff.complete();
  }

  function clearQueue() {
    const handoff = captureFocusHandoff(listEl);
    const cleared = playerStore.clearAddedToQueue();
    if (cleared.length === 0) return;
    const count = cleared.length;
    announcement = formatQueueClearAnnouncement(count);
    scheduleUndoableToast({
      message: `Cleared ${count} ${count === 1 ? 'song' : 'songs'} from queue`,
      description: count === 1 ? cleared[0].title : undefined,
      onUndo: () => {
        if (playerStore.restoreAddedToQueue(cleared)) {
          announcement = formatQueueRestoreAnnouncement(count);
        }
      }
    });
    void handoff.moveAfterTick([
      () => scroller?.querySelector<HTMLElement>('[data-queue-menu]'),
      () => scroller?.querySelector<HTMLElement>('[data-queue-handle]'),
      () => scroller?.querySelector<HTMLElement>('button:not([disabled])'),
      () => emptyStateEl,
      () => nowPlayingHeadingEl
    ]);
  }

  const moreCount = $derived(upNextLength - shown + (repeatLoopLength - shownLoop));
</script>

{#snippet sectionHeader(section: Section, isFirst: boolean)}
  <div class="flex min-h-11 items-end justify-between gap-3 px-4 pt-4 pb-1.5">
    <div class="min-w-0">
      <h3 class="text-headline md:text-[0.9375rem] md:font-semibold">
        {section.kind === 'added' ? 'Next in queue' : 'Up next'}
      </h3>
      {#if repeat === 'one' && isFirst}
        <p class="text-footnote text-muted-foreground">Plays after repeat ends</p>
      {/if}
    </div>
    {#if section.kind === 'added' && editable}
      <button
        type="button"
        class="text-subheadline text-muted-foreground focus-visible:ring-ring pointer-fine:hover:text-foreground relative rounded-full px-1 font-medium after:absolute after:-inset-x-2 after:-inset-y-3 after:content-[''] focus-visible:ring-2 focus-visible:outline-hidden"
        onclick={clearQueue}
      >
        Clear queue
      </button>
    {/if}
  </div>
{/snippet}

{#snippet coverAndText(song: PlayerSong, eager = false)}
  <Cover
    {eager}
    artist={song.artist}
    title={song.album ?? song.title}
    coverUrl={song.coverUrl}
    size={48}
    corner={6}
    dprCap={3}
    class="md:size-10!"
  />
  <span class="flex min-w-0 flex-1 flex-col">
    <span class="text-body truncate md:text-sm md:font-medium">{song.title}</span>
    <span class="text-subheadline text-muted-foreground md:text-nav truncate">{song.artist}</span>
  </span>
{/snippet}

<div
  bind:this={scroller}
  class={cn(
    'no-scrollbar min-h-0 flex-1 overflow-y-auto overscroll-contain pb-6',
    '[mask-image:linear-gradient(to_bottom,transparent,#000_12px,#000_calc(100%-24px),transparent)]',
    wide ? 'pt-0' : 'pt-1'
  )}
>
  {#if current}
    <div class="flex min-h-11 items-end justify-between gap-3 px-4 pt-2 pb-1.5">
      <h3
        bind:this={nowPlayingHeadingEl}
        tabindex="-1"
        class="text-headline focus-visible:ring-ring rounded-sm focus-visible:ring-2 focus-visible:outline-hidden md:text-[0.9375rem] md:font-semibold"
      >
        Now playing
      </h3>
      <div class="flex shrink-0 items-center gap-2">
        {#if repeat === 'one'}
          <span
            class="text-footnote inline-flex shrink-0 items-center gap-1.5 font-medium text-[var(--np-liked,var(--primary))]"
          >
            <Repeat1 class="size-3.5 shrink-0" aria-hidden="true" />
            Repeating this song
          </span>
        {/if}
        {#if canSaveAsPlaylist}
          <button
            type="button"
            class="text-footnote focus-visible:ring-ring bg-secondary pointer-fine:hover:bg-secondary-hover relative inline-flex h-8 shrink-0 items-center gap-1.5 rounded-full px-3 font-medium after:absolute after:-inset-x-1 after:-inset-y-1.5 after:content-[''] focus-visible:ring-2 focus-visible:outline-hidden"
            onclick={onSaveAsPlaylist}
          >
            <ListPlus class="size-4 shrink-0" aria-hidden="true" />
            <span>Save as playlist</span>
          </button>
        {/if}
      </div>
    </div>
    <div class="flex h-16 items-center gap-3 px-4 md:h-14">
      {@render coverAndText(current)}
    </div>
  {/if}

  {#if showEmptyState}
    <div
      bind:this={emptyStateEl}
      tabindex="-1"
      class="focus-visible:ring-ring focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset"
    >
      <EmptyState
        icon={ListMusic}
        title="Nothing up next"
        hint={
          editable
            ? 'Swipe right on a song, or choose Add to queue in its menu, to play it next.'
            : 'This music is playing on another device, and its queue is there.'
        }
      />
    </div>
  {/if}

  <div bind:this={listEl}>
    {#each sections as section, sectionIdx (`${section.kind}:${section.start}`)}
      {@render sectionHeader(section, sectionIdx === 0)}
      <ol class="relative" aria-label={section.kind === 'added' ? 'Next in queue' : 'Up next'}>
        {#each upNext.slice(section.start, section.end) as song, i (keys[section.start + i])}
          {@const pos = section.start + i}
          {@const dragging = reorder.activePos === pos}
          {@const offset = reorder.offsetFor(pos)}
          {@const key = keys[pos]}
          {#if !buildState.isBuilt(key)}
            <li
              class="h-16 md:h-14"
              data-queue-key={key}
              style:transform={offset ? `translateY(${offset}px)` : undefined}
            >
              <span class="sr-only">{song.title}, {song.artist}</span>
            </li>
          {:else}
            <li
              data-queue-key={key}
              use:swipeRow={{
                side: 'trailing',
                tone: 'destructive',
                icon: REMOVE_FROM_QUEUE_ICON,
                onswipe: () => remove(pos, song),
                disabled: !editable || reorder.isDragging
              }}
              class={cn(
                'group relative flex h-16 items-center pr-1 md:h-14',
                dragging
                  ? 'z-10 rounded-lg bg-[var(--np-fill)] shadow-lg backdrop-blur-xl'
                  : reorder.isDragging && 'transition-transform duration-200 ease-out'
              )}
              style:transform={offset ? `translateY(${offset}px)` : undefined}
              {@attach dragging ? glassSurface({ ...panelGlass, blur: 4 }) : undefined}
            >
              <button
                type="button"
                class="focus-visible:ring-ring flex h-full min-w-0 flex-1 items-center gap-3 rounded-lg pl-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset active:bg-[var(--np-fill)]"
                aria-label={`Play ${song.title} by ${song.artist} now`}
                disabled={!editable}
                onclick={() => playerStore.skipToInQueue(pos)}
              >
                {@render coverAndText(song, true)}
              </button>
              {#if editable}
                <QueueRowMenu
                  {song}
                  {pos}
                  {section}
                  onmove={(to) => moveRow(pos, to, section, song, 'data-queue-menu')}
                  onremove={() => remove(pos, song)}
                />
                <button
                  type="button"
                  data-queue-handle={pos}
                  data-drag-ignore
                  class={cn(
                    'text-muted-foreground focus-visible:ring-ring grid size-11 shrink-0 touch-none place-items-center rounded-full select-none focus-visible:ring-2 focus-visible:outline-hidden',
                    dragging ? 'text-foreground cursor-grabbing' : 'cursor-grab'
                  )}
                  aria-label={`Reorder ${song.title}`}
                  aria-describedby="mh-queue-reorder-hint"
                  onpointerdown={(e) => {
                    if (editable) reorder.start(e, pos, section);
                  }}
                  onpointermove={reorder.move}
                  onpointerup={reorder.end}
                  onpointercancel={reorder.end}
                  onkeydown={(e) => onHandleKeydown(e, pos, section, song)}
                >
                  <Menu class="size-5" />
                </button>
              {/if}
            </li>
          {/if}
        {/each}
      </ol>
    {/each}

    {#if shownLoop > 0}
      <div class="flex min-h-11 items-end justify-between gap-3 px-4 pt-4 pb-1.5">
        <h3 class="text-headline flex items-center gap-2 md:text-[0.9375rem] md:font-semibold">
          <span>Repeating from start</span>
          <Repeat
            class="size-4 shrink-0 text-[var(--np-liked,var(--primary))]"
            aria-hidden="true"
          />
        </h3>
      </div>
      <ol class="relative" aria-label="Repeating from start">
        {#each repeatLoop as song, i (loopKeys[i])}
          {@const key = loopKeys[i]}
          {#if !buildState.isBuilt(key)}
            <li class="h-16 md:h-14" data-queue-key={key}>
              <span class="sr-only">{song.title}, {song.artist}</span>
            </li>
          {:else}
            <li data-queue-key={key} class="group relative flex h-16 items-center md:h-14">
              <button
                type="button"
                class="focus-visible:ring-ring flex h-full min-w-0 flex-1 items-center gap-3 rounded-lg px-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset active:bg-[var(--np-fill)]"
                aria-label={`Play ${song.title} by ${song.artist} now`}
                disabled={!editable}
                onclick={() => playerStore.skipToRepeatLoop(i)}
              >
                {@render coverAndText(song, true)}
              </button>
            </li>
          {/if}
        {/each}
      </ol>
    {/if}
  </div>

  {#if moreCount > 0}
    <div class="flex items-center justify-between gap-3 px-4 pt-3">
      <p class="text-footnote text-muted-foreground">
        and {moreCount.toLocaleString()} more {moreCount === 1 ? 'song' : 'songs'}
      </p>
      <button
        type="button"
        class="text-subheadline focus-visible:ring-ring bg-secondary pointer-fine:hover:bg-secondary-hover h-11 shrink-0 rounded-full px-4 font-medium focus-visible:ring-2 focus-visible:outline-hidden md:h-8 md:px-3"
        onclick={() => (listRows += LIST_ROWS)}
      >
        Show more
      </button>
    </div>
  {/if}

  <span id="mh-queue-reorder-hint" class="sr-only">Use the up and down arrow keys to move it.</span>
  <span class="sr-only" role="status" aria-live="polite">{announcement}</span>
</div>
