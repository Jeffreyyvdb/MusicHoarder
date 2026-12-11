<script lang="ts">
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    ExternalLink,
    FolderDown,
    ListVideo,
    Loader2,
    Menu,
    Pencil,
    Play,
    Trash2
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import ShuffleToggle from '#lib/components/v2/ShuffleToggle.svelte';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import DownloadButton from '#lib/components/v2/DownloadButton.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import TrackRowText from '#lib/components/v2/TrackRowText.svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { swipeRow } from '#lib/actions/swipe-row.ts';
  import { ADD_TO_QUEUE_ICON, queueSong } from '#lib/queue/queue-actions.ts';
  import {
    rowCoverFallbackForSong,
    rowCoverUrlForSong,
    toPlayerSong,
    type ApiSong
  } from '#lib/api-client.ts';
  import { formatDuration, formatTotalDuration } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { missingLabel, playlistKindLabel, trackCountLabel, sourceLabel } from '#lib/playlists.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { playlistSongs, playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { artistOf, titleOf } from '#lib/track-list-view.svelte.ts';
  import { scheduleUndoableToast } from '#lib/undo-toast.ts';
  import { cn } from '#lib/utils.ts';
  import { createPlaylistPagination } from './playlist-pagination.svelte.ts';
  import {
    applyPendingOrder,
    computePlaylistReorder,
    createPlaylistReorderQueue,
    formatPlaylistMoveAnnouncement,
    playlistReorderBounds,
    playlistRowMoveCapabilities,
    type PendingPlaylistOrder
  } from './playlist-reorder.ts';

  // A playlist's page (/playlists/[id]): the album page's shape — cover, name, Play / Shuffle — over
  // the songs in play order. A synced playlist lists its own tracks first, then "Added here"; only
  // the added ones can be removed here (the rest belong to the remote playlist).
  type Props = { id: number };
  const { id }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  $effect(() => {
    playlistsStore.revalidate();
    songsStore.revalidate();
    songsStore.startLive();
    return () => songsStore.stopLive();
  });

  const playlist = $derived(playlistsStore.byId.get(id) ?? null);
  let pendingRemoval = $state(new Set<string>());
  let pendingOrder = $state<PendingPlaylistOrder | null>(null);
  const removalKey = (playlistId: number, songId: number) => `${playlistId}:${songId}`;
  function setPendingRemoval(key: string, pending: boolean) {
    const next = new Set(pendingRemoval);
    if (pending) next.add(key);
    else next.delete(key);
    pendingRemoval = next;
  }

  const allSongs = $derived(playlist ? playlistSongs(playlist, songsStore.songsById) : []);
  const orderedSongs = $derived(
    playlist ? applyPendingOrder(allSongs, pendingOrder, playlist.id) : []
  );
  const songs = $derived(
    !playlist || pendingRemoval.size === 0
      ? orderedSongs
      : orderedSongs.filter((s) => !pendingRemoval.has(removalKey(playlist.id, s.id)))
  );
  const isLoadingPlaylist = $derived(
    !playlist && (playlistsStore.isLoading || !playlistsStore.hasLoaded)
  );
  const isLoadingTracks = $derived(
    Boolean(playlist) && songs.length === 0 && songsStore.isLoading && songsStore.songs.length === 0
  );

  $effect(() => {
    if (isLoadingPlaylist) {
      liveAnnouncer.announce('Loading playlist…', {
        politeness: 'polite',
        channel: 'playlist-detail-loading'
      });
    }
  });

  $effect(() => {
    if (isLoadingTracks) {
      liveAnnouncer.announce('Loading tracks…', {
        politeness: 'polite',
        channel: 'playlist-detail-tracks-loading'
      });
    }
  });
  const added = $derived(new Set(playlist?.addedSongIds ?? []));
  // Where "Added here" starts in a synced playlist (songs after it were added in MusicHoarder).
  const firstAddedIndex = $derived(playlist?.source ? songs.findIndex((s) => added.has(s.id)) : -1);
  const totalSeconds = $derived(songs.reduce((sum, s) => sum + (s.durationSeconds ?? 0), 0));
  const heroMeta = $derived.by(() => {
    if (!playlist) return '';
    const parts = [songs.length === 0 ? 'Empty' : trackCountLabel(songs.length)];
    if (totalSeconds > 0) parts.push(formatTotalDuration(totalSeconds));
    return parts.join(' · ');
  });
  const missing = $derived(playlist ? missingLabel(playlist) : null);

  $effect(() => {
    if (playlist) tabMemory.setTitle(page.url, playlist.name);
  });
  const desktopBack = $derived(
    compact ? undefined : tabMemory.backTarget(page.url, page.data.user)
  );

  // Long playlists (a synced Liked Songs runs to thousands) render in pages as you scroll, rather
  // than mounting every row and its menu up front.
  const pagination = createPlaylistPagination(() => id);
  let sentinel = $state<HTMLElement | null>(null);
  $effect(() => {
    if (!sentinel) return;
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) pagination.loadMore();
      },
      { rootMargin: '600px' }
    );
    observer.observe(sentinel);
    return () => observer.disconnect();
  });
  const visible = $derived(songs.slice(0, pagination.shown));
  const reorderBounds = $derived(playlistReorderBounds(playlist, songs, visible.length));

  // ── Reorder (drag, keyboard & menu) ─────────────────────────────────────────
  const reorderQueue = createPlaylistReorderQueue(
    (playlistId, songIds) => playlistsStore.reorder(playlistId, songIds),
    {
      setPending: (next) => {
        pendingOrder = next;
      },
      getPending: () => pendingOrder,
      onError: (err) => {
        toast.error('Couldn’t reorder playlist', {
          description: err instanceof Error ? err.message : undefined
        });
      }
    }
  );

  let scroller = $state<HTMLElement | null>(null);
  let drag = $state<{
    pos: number;
    start: number;
    end: number;
    pointerId: number;
    y0: number;
    scroll0: number;
    clientY: number;
    rowH: number;
  } | null>(null);

  /** Bumped when an edge scroll moves the list under a still finger (scrollTop is not reactive). */
  let scrollTick = $state(0);
  /** How far the dragged row has travelled: the finger, plus what the list scrolled under it. */
  const dragDy = $derived.by(() => {
    void scrollTick;
    return drag ? drag.clientY - drag.y0 + ((scroller?.scrollTop ?? 0) - drag.scroll0) : 0;
  });
  const dragTarget = $derived.by(() => {
    if (!drag) return -1;
    const raw = drag.pos + Math.round(dragDy / drag.rowH);
    return Math.min(drag.end - 1, Math.max(drag.start, raw));
  });

  /** How far a row is moved while a drag is on: the dragged one follows the finger. */
  function offsetFor(pos: number): number {
    if (!drag) return 0;
    const { rowH } = drag;
    if (pos === drag.pos) {
      const min = (drag.start - drag.pos) * rowH;
      const max = (drag.end - 1 - drag.pos) * rowH;
      return Math.min(max, Math.max(min, dragDy));
    }
    if (dragTarget > drag.pos && pos > drag.pos && pos <= dragTarget) return -rowH;
    if (dragTarget < drag.pos && pos < drag.pos && pos >= dragTarget) return rowH;
    return 0;
  }

  function startDrag(e: PointerEvent, pos: number) {
    const bounds = reorderBounds;
    if (!bounds || drag || (e.pointerType === 'mouse' && e.button !== 0)) return;
    const handle = e.currentTarget as HTMLElement;
    const row = handle.closest('li');
    if (!row || row.offsetHeight <= 0) return;
    e.preventDefault();
    // The row's swipe-to-queue and long-press listen on the row; a drag by the handle is neither.
    e.stopPropagation();
    try {
      handle.setPointerCapture(e.pointerId);
    } catch {
      return;
    }
    drag = {
      pos,
      start: bounds.start,
      end: bounds.end,
      pointerId: e.pointerId,
      y0: e.clientY,
      scroll0: scroller?.scrollTop ?? 0,
      clientY: e.clientY,
      rowH: row.offsetHeight
    };
  }

  function moveDrag(e: PointerEvent) {
    if (!drag || e.pointerId !== drag.pointerId) return;
    drag.clientY = e.clientY;
    edgeScroll();
  }

  function endDrag(e: PointerEvent) {
    if (!drag || e.pointerId !== drag.pointerId) return;
    const from = drag.pos;
    const to = dragTarget;
    drag = null;
    stopEdgeScroll();
    if (e.type === 'pointerup' && to >= 0 && to !== from) {
      const song = songs[from];
      if (song) moveRow(from, to, song);
    }
  }

  // Near the scroller's top or bottom edge a drag scrolls the list, so a row can travel further
  // than the screen. Frames are asked for only while that is happening.
  const EDGE_ZONE = 56;
  const EDGE_SPEED = 10;
  let edgeFrame: number | null = null;
  function edgeScroll() {
    if (edgeFrame !== null || !drag || !scroller) return;
    const step = () => {
      edgeFrame = null;
      if (!drag || !scroller) return;
      const rect = scroller.getBoundingClientRect();
      const y = drag.clientY;
      let delta = 0;
      if (y < rect.top + EDGE_ZONE) delta = -EDGE_SPEED;
      else if (y > rect.bottom - EDGE_ZONE) delta = EDGE_SPEED;
      if (delta === 0) return;
      const before = scroller.scrollTop;
      scroller.scrollTop = before + delta;
      if (scroller.scrollTop === before) return;
      scrollTick += 1;
      edgeFrame = requestAnimationFrame(step);
    };
    edgeFrame = requestAnimationFrame(step);
  }
  function stopEdgeScroll() {
    if (edgeFrame !== null) cancelAnimationFrame(edgeFrame);
    edgeFrame = null;
  }
  $effect(() => () => stopEdgeScroll());

  function moveRow(
    from: number,
    to: number,
    song: ApiSong,
    focusAttr?: 'data-playlist-handle' | 'data-playlist-menu'
  ) {
    const currentPlaylist = playlist;
    const bounds = reorderBounds;
    if (!currentPlaylist || !bounds) return;
    const computed = computePlaylistReorder(currentPlaylist, songs, from, to, bounds);
    if (!computed) return;
    void reorderQueue.enqueue(
      currentPlaylist.id,
      computed.nextDisplayedIds,
      computed.payloadSongIds
    );
    liveAnnouncer.announce(formatPlaylistMoveAnnouncement(titleOf(song), to, bounds), {
      politeness: 'polite',
      channel: 'playlist-detail-reorder'
    });
    if (focusAttr) {
      // Keep focus on the moved song's control, which is now at another row index.
      requestAnimationFrame(() => {
        scroller?.querySelector<HTMLElement>(`[${focusAttr}="${to}"]`)?.focus();
      });
    }
  }

  function onHandleKeydown(e: KeyboardEvent, pos: number, song: ApiSong) {
    if (!reorderBounds) return;
    const step = e.key === 'ArrowUp' ? -1 : e.key === 'ArrowDown' ? 1 : 0;
    if (step === 0) return;
    e.preventDefault();
    moveRow(pos, pos + step, song, 'data-playlist-handle');
  }

  // ── playback ────────────────────────────────────────────────────────────────
  function fallbackArtist(s: ApiSong): string {
    return (s.albumArtist ?? s.artist ?? '').trim() || 'Unknown Artist';
  }
  // Each playlist remembers its own Shuffle, off until turned on.
  const shuffleScope = $derived(shuffleScopes.playlist(id));
  /**
   * Plays `list` from `from`, in the playlist's remembered shuffle state. Never pauses: every caller
   * is labelled Play, or is a tap. `shuffle` is Play's: shuffled, it starts at a random song.
   */
  function playQueue(list: ApiSong[], from = 0, shuffle?: boolean) {
    if (!playlist) return;
    void playerStore.startQueue(
      list.map((s) => toPlayerSong(s, fallbackArtist(s))),
      from,
      { shuffle, source: { label: playlist.name, href: `/playlists/${id}`, shuffleScope } }
    );
  }
  /** Play: the playlist from the top, or from a random song with its Shuffle on. */
  function playAll() {
    playQueue(songs, 0, playerStore.shuffleFor(shuffleScope));
  }
  function activate(song: ApiSong, index: number) {
    if (compact) {
      activateTrack(song.id, () => playQueue(songs, index));
      return;
    }
    if (songDetail.isOpen && songDetail.target?.songId === song.id) songDetail.close();
    else songDetail.open(song.id, undefined, { play: () => playQueue(songs, index) });
  }

  type RowMenu = { openAt: (point: LongPressPoint) => void };
  const menus: Record<number, RowMenu | undefined> = {};

  // ── editing ─────────────────────────────────────────────────────────────────
  let renameOpen = $state(false);
  let deleteOpen = $state(false);
  let heroTitleEl = $state<HTMLElement | null>(null);

  async function commitRemoveSong(playlistId: number, song: ApiSong) {
    const key = removalKey(playlistId, song.id);
    if (!pendingRemoval.has(key)) return;
    try {
      await playlistsStore.removeSong(playlistId, song.id);
    } catch (err) {
      toast.error(`Couldn't remove “${titleOf(song)}”`, {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      setPendingRemoval(key, false);
    }
  }

  function removeSong(song: ApiSong) {
    if (!playlist) return;
    const playlistId = playlist.id;
    const playlistName = playlist.name;
    const key = removalKey(playlistId, song.id);
    if (pendingRemoval.has(key)) return;
    setPendingRemoval(key, true);
    scheduleUndoableToast({
      message: `Removed from ${playlistName}`,
      description: titleOf(song),
      onUndo: () => {
        setPendingRemoval(key, false);
      },
      onCommit: () => {
        void commitRemoveSong(playlistId, song);
      }
    });
  }

  async function rename(name: string) {
    if (!playlist) return;
    await playlistsStore.rename(playlist.id, name);
  }

  async function setExport(on: boolean) {
    if (!playlist) return;
    try {
      await playlistsStore.setExport(playlist.id, on);
      toast.success(on ? 'Exporting to your library' : 'No longer exported', {
        description: on
          ? 'Written as a playlist file in the library’s Playlists folder within a minute, for Navidrome, Plex and Jellyfin.'
          : 'Its playlist file was removed from the library’s Playlists folder.'
      });
    } catch (err) {
      toast.error('Could not change the export', {
        description: err instanceof Error ? err.message : undefined
      });
    }
  }

  async function deleteIt() {
    if (!playlist) return;
    const name = playlist.name;
    try {
      await playlistsStore.remove(playlist.id);
      toast.success(`Deleted ${name}`);
      // Back to where the playlist was opened from (normally the list), not forward onto it.
      void tabMemory.goBack(
        tabMemory.backTarget(page.url, page.data.user) ?? { label: 'Playlists', href: '/playlists' }
      );
    } catch (err) {
      toast.error('Could not delete the playlist', {
        description: err instanceof Error ? err.message : undefined
      });
    }
  }
</script>

{#snippet downloadButton()}
  {#if playlist}
    <DownloadButton
      collection={{
        id: `playlist:${playlist.id}`,
        title: playlist.name,
        subtitle: playlistKindLabel(playlist),
        artwork: songs[0] ? rowCoverUrlForSong(songs[0]) : null
      }}
      {songs}
    />
  {/if}
{/snippet}

{#snippet playButtons()}
  {#if compact}
    <div class="flex w-full gap-3">
      <Button variant="gray" size="pill" class="text-primary flex-1" onclick={playAll}>
        <Play fill="currentColor" /> Play
      </Button>
      <ShuffleToggle scope={shuffleScope} appearance="pill" class="flex-1" />
      {@render downloadButton()}
    </div>
  {:else}
    <div class="flex shrink-0 gap-2">
      <Button size="sm" class="h-8 gap-1.5 rounded-full px-3" onclick={playAll}>
        <Play class="size-4" fill="currentColor" /> Play
      </Button>
      <ShuffleToggle scope={shuffleScope} appearance="sm" />
      {@render downloadButton()}
    </div>
  {/if}
{/snippet}

{#snippet moreItems()}
  {#if playlist}
    {#if !playlist.source}
      <DropdownMenu.Item onSelect={() => (renameOpen = true)}>
        <Pencil /> Rename…
      </DropdownMenu.Item>
    {/if}
    {#if playlist.source?.url}
      <DropdownMenu.Item
        onSelect={() => window.open(playlist.source?.url ?? '', '_blank', 'noopener')}
      >
        <ExternalLink /> Open in {sourceLabel(playlist.source.type)}
      </DropdownMenu.Item>
    {/if}
    {#if playlistsStore.canExport}
      <DropdownMenu.CheckboxItem
        checked={playlist.exportToLibrary}
        onCheckedChange={(on) => void setExport(on)}
      >
        <FolderDown /> Export to library
      </DropdownMenu.CheckboxItem>
    {/if}
    {#if !playlist.source}
      <DropdownMenu.Separator />
      <DropdownMenu.Item variant="destructive" onSelect={() => (deleteOpen = true)}>
        <Trash2 /> Delete playlist…
      </DropdownMenu.Item>
    {/if}
  {/if}
{/snippet}

{#snippet songRow(song: ApiSong, index: number)}
  {@const isLoaded = playerStore.currentSong?.id === song.id}
  {@const isReorderable =
    reorderBounds !== null && index >= reorderBounds.start && index < reorderBounds.end}
  {@const moveCaps = playlistRowMoveCapabilities(index, reorderBounds)}
  {@const dragging = drag?.pos === index}
  {@const offset = offsetFor(index)}
  <li
    use:longpress={{ onlongpress: (p) => menus[song.id]?.openAt(p), disabled: drag !== null }}
    use:swipeRow={{
      side: 'leading',
      tone: 'primary',
      icon: ADD_TO_QUEUE_ICON,
      onswipe: () => queueSong(song),
      disabled: drag !== null
    }}
    oncontextmenu={(e) => {
      e.preventDefault();
      menus[song.id]?.openAt({ x: e.clientX, y: e.clientY });
    }}
    class={cn(
      'group has-[[data-row-main]:active]:bg-accent md:hover:bg-accent relative flex min-h-16 items-center pr-1 transition-colors duration-100 md:min-h-14 md:rounded-lg',
      dragging
        ? 'bg-background/95 z-10 rounded-lg shadow-lg backdrop-blur-xl'
        : drag && 'transition-transform duration-200 ease-out',
      !drag &&
        index < songs.length - 1 &&
        index + 1 !== firstAddedIndex &&
        "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[76px] after:h-(--hairline) after:content-[''] md:after:left-[68px]"
    )}
    style:transform={offset ? `translateY(${offset}px)` : undefined}
  >
    <button
      type="button"
      data-row-main=""
      onclick={() => activate(song, index)}
      aria-current={isLoaded ? 'true' : undefined}
      class="focus-visible:ring-ring flex min-h-16 min-w-0 flex-1 items-center gap-3 pl-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:min-h-14 md:pl-2"
    >
      <span class="relative shrink-0">
        <Cover
          artist={fallbackArtist(song)}
          title={song.album ?? titleOf(song)}
          coverUrl={rowCoverUrlForSong(song)}
          fallbackUrl={rowCoverFallbackForSong(song)}
          size={48}
          corner={6}
          dprCap={3}
          class="md:size-10!"
        />
        {#if isLoaded}
          <span
            class="absolute inset-0 grid place-items-center rounded-[6px] bg-black/45 text-white"
            aria-hidden="true"
          >
            <span class={cn('mh-eq', playerStore.isPlaying && 'is-playing')}>
              <i></i><i></i><i></i>
            </span>
          </span>
        {/if}
      </span>
      <TrackRowText
        {song}
        loaded={isLoaded}
        opensPlayer={isLoaded && compact}
        secondary={`${artistOf(song)}${song.album ? ` · ${song.album}` : ''}`}
      />
      <span class="text-muted-foreground hidden text-xs tabular-nums md:inline">
        {formatDuration(song.durationSeconds)}
      </span>
    </button>
    <TrackRowMenu
      bind:this={() => menus[song.id], (m) => (menus[song.id] = m)}
      {song}
      onplay={() => playQueue(songs, index)}
      onremove={added.has(song.id) ? () => void removeSong(song) : undefined}
      onmoveup={moveCaps.canMoveUp
        ? () => moveRow(index, index - 1, song, 'data-playlist-menu')
        : undefined}
      onmovedown={moveCaps.canMoveDown
        ? () => moveRow(index, index + 1, song, 'data-playlist-menu')
        : undefined}
      onmovetotop={moveCaps.canMoveToTop && reorderBounds
        ? () => moveRow(index, reorderBounds.start, song, 'data-playlist-menu')
        : undefined}
      triggerProps={isReorderable
        ? { 'data-playlist-menu': index, 'data-drag-ignore': '' }
        : undefined}
    />
    {#if isReorderable}
      <button
        type="button"
        data-playlist-handle={index}
        data-drag-ignore
        class={cn(
          'text-muted-foreground focus-visible:ring-ring grid size-11 shrink-0 touch-none place-items-center rounded-full select-none focus-visible:ring-2 focus-visible:outline-hidden',
          dragging ? 'text-foreground cursor-grabbing' : 'cursor-grab'
        )}
        aria-label={`Reorder ${titleOf(song)}`}
        aria-describedby="mh-playlist-reorder-hint"
        onpointerdown={(e) => startDrag(e, index)}
        onpointermove={moveDrag}
        onpointerup={endDrag}
        onpointercancel={endDrag}
        onkeydown={(e) => onHandleKeydown(e, index, song)}
      >
        <Menu class="size-5" />
      </button>
    {/if}
  </li>
{/snippet}

{#if !playlist}
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2 title="Playlist" back={desktopBack} />
    {#if playlistsStore.isLoading || !playlistsStore.hasLoaded}
      <p
        role="status"
        class="text-subheadline text-muted-foreground flex items-center justify-center gap-2 py-16"
      >
        <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading playlist…
      </p>
    {:else if playlistsStore.error}
      <LoadErrorState
        variant="empty"
        title="Couldn't load playlist"
        detail={playlistsStore.error}
        retrying={playlistsStore.isLoading}
        announceChannel="playlist-detail-error"
        onRetry={() => playlistsStore.load()}
      />
    {:else}
      <EmptyState
        icon={ListVideo}
        title="Playlist not found"
        hint="It may have been deleted, or it belongs to another account."
        action={{ label: 'All playlists', onclick: () => void goto('/playlists') }}
      />
    {/if}
  </ScrollArea>
{:else}
  <ScrollArea bind:viewportRef={scroller} class="min-h-0 flex-1">
    <!-- No large title: the hero carries the name, and the bar's inline title fades in once it
         scrolls under the bar (the album page's pattern). -->
    <PageToolbarV2
      title={playlist.name}
      largeTitle={false}
      collapseAfter={heroTitleEl}
      back={desktopBack}
      more={moreItems}
    />

    <div
      class="flex flex-col items-center px-4 pt-2 text-center md:flex-row md:items-end md:gap-7 md:px-7 md:text-left"
    >
      <div class="w-60 shrink-0 md:w-[232px]">
        <PlaylistCover
          {playlist}
          size={240}
          corner={10}
          dprCap={3}
          class="aspect-square h-auto! w-full! shadow-[0_12px_32px_rgb(0_0_0/0.28)]!"
        />
      </div>
      <div
        class="mt-4 flex w-full min-w-0 flex-1 flex-col items-center gap-0.5 md:mt-0 md:w-auto md:items-start"
      >
        <h2
          bind:this={heroTitleEl}
          class="text-title-2 max-w-full text-balance md:text-[28px] md:leading-tight"
        >
          {playlist.name}
        </h2>
        {#if playlist.source?.url}
          <a
            href={playlist.source.url}
            target="_blank"
            rel="noopener noreferrer"
            class="text-title-3 text-primary relative flex max-w-full font-normal after:absolute after:inset-x-0 after:-inset-y-2.5 after:content-[''] hover:underline md:text-lg"
          >
            <span class="block truncate">{playlistKindLabel(playlist)}</span>
          </a>
        {:else}
          <p class="text-title-3 text-muted-foreground font-normal md:text-lg">
            {playlistKindLabel(playlist)}
          </p>
        {/if}
        <p class="text-footnote text-muted-foreground mt-1">{heroMeta}</p>
        {#if missing}
          <p class="text-footnote text-muted-foreground">{missing}</p>
        {/if}
        {#if songs.length > 0}
          <div class="mt-4 w-full md:w-auto">
            {@render playButtons()}
          </div>
        {/if}
      </div>
    </div>

    <div class="pt-4 pb-6 md:px-5">
      {#if songs.length === 0}
        {#if songsStore.error && songsStore.songs.length === 0}
          <LoadErrorState
            variant="empty"
            title="Couldn't load tracks"
            detail={songsStore.error}
            retrying={songsStore.isLoading}
            onRetry={() => void songsStore.loadSongs()}
          />
        {:else if songsStore.isLoading && songsStore.songs.length === 0}
          <p
            role="status"
            class="text-subheadline text-muted-foreground flex items-center justify-center gap-2 py-12"
          >
            <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading tracks…
          </p>
        {:else if playlist.source}
          <EmptyState
            icon={ListVideo}
            title="Nothing here yet"
            hint={playlist.missingCount > 0
              ? 'None of its tracks are in your library yet. They play here as the wishlist brings them in.'
              : 'Tracks you add from any track’s ⋯ menu play here too.'}
          />
        {:else}
          <EmptyState
            icon={ListVideo}
            title="This playlist is empty"
            hint="Pick Add to playlist… from any track’s ⋯ menu, in My tracks, an album or Now Playing."
          />
        {/if}
      {:else}
        <ul aria-label="Tracks">
          {#each visible as song, index (song.id)}
            {#if index === firstAddedIndex && index > 0}
              <li class="px-4 pt-5 pb-1 md:px-2" role="presentation">
                <h3 class="text-footnote text-muted-foreground font-semibold md:text-xs">
                  Added here
                </h3>
              </li>
            {/if}
            {@render songRow(song, index)}
          {/each}
        </ul>
        {#if visible.length < songs.length}
          <div bind:this={sentinel} class="h-px" aria-hidden="true"></div>
        {/if}
        {#if reorderBounds}
          <span id="mh-playlist-reorder-hint" class="sr-only">
            Use the up and down arrow keys to move it.
          </span>
        {/if}
      {/if}
    </div>
  </ScrollArea>

  <PlaylistNameSheet
    bind:open={renameOpen}
    title="Rename Playlist"
    actionLabel="Save"
    initialName={playlist.name}
    onsubmit={rename}
  />

  <AlertDialog.Root bind:open={deleteOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Delete “{playlist.name}”?</AlertDialog.Title>
        <AlertDialog.Description>
          The playlist goes, and its file in your library’s Playlists folder with it. The tracks
          stay in your library.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action variant="destructive" onclick={() => void deleteIt()}>
          Delete playlist
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}
