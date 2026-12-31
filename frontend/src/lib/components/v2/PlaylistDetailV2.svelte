<script lang="ts">
  import TrackSelectionBadge from '#lib/components/v2/TrackSelectionBadge.svelte';
  import TrackSelectionRowCheckbox from '#lib/components/v2/TrackSelectionRowCheckbox.svelte';
  import TrackSelectionToggleButton from '#lib/components/v2/TrackSelectionToggleButton.svelte';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { panelGlass } from '#lib/glass/surfaces.ts';
  import { untrack } from 'svelte';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    ArrowDownToLine,
    ArrowUpDown,
    ExternalLink,
    FileSpreadsheet,
    FileText,
    FolderDown,
    ListVideo,
    Loader2,
    LogOut,
    Menu,
    Pencil,
    Plus,
    Search,
    Share,
    SlidersHorizontal,
    Trash2,
    Users
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import PlaybackActionBar from '#lib/components/v2/PlaybackActionBar.svelte';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import type { DropdownMenuModule } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import AddTracksSheet from '#lib/components/v2/AddTracksSheet.svelte';
  import BulkTrackActionBar from '#lib/components/v2/BulkTrackActionBar.svelte';
  import DownloadButton from '#lib/components/v2/DownloadButton.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PlaylistCollaboratorsSheet from '#lib/components/v2/PlaylistCollaboratorsSheet.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import type { PlaylistSaveResult } from '#lib/components/v2/playlist-name-sheet-state.ts';
  import SmartPlaylistBuilderSheet from '#lib/components/v2/SmartPlaylistBuilderSheet.svelte';
  import type { SmartPlaylistRules } from '#lib/api/playlists.ts';
  import TrackRowCover from '#lib/components/v2/TrackRowCover.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import TrackRowText from '#lib/components/v2/TrackRowText.svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { swipeRow } from '#lib/actions/swipe-row.ts';
  import { ADD_TO_QUEUE_ICON, queueSong } from '#lib/queue/queue-actions.ts';
  import { resolvePlaylistCoverUrl } from '#lib/api/playlists.ts';
  import { rowCoverFallbackForSong, rowCoverUrlForSong, type ApiSong } from '#lib/api/songs.ts';
  import { canBrowserDownload, downloadWithPreflight } from '#lib/browser-download.ts';
  import { getPlaylistDownloadUrl, getPlaylistExportUrl, toPlayerSong } from '#lib/media-urls.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { formatDuration, formatTotalDuration } from '#lib/formatters.ts';
  import { activeMenuContainer, captureListRemovalHandoff } from '#lib/focus-handoff.ts';
  import { createDragReorder } from '#lib/hooks/drag-reorder.svelte.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import {
    defaultPlaylistSortDir,
    formatPlaylistSortAriaLabel,
    isPlaylistSortDir,
    isPlaylistSortKey,
    PLAYLIST_SORT_KEYS,
    PLAYLIST_SORT_LABELS,
    type PlaylistSortDir,
    type PlaylistSortKey
  } from '#lib/playlist-sort-prefs.ts';
  import {
    canCollaborate,
    canEditTracks,
    isCollaborative,
    isPlaylistOwner,
    isSmart,
    missingLabel,
    playlistKindLabel,
    trackCountLabel,
    isSynced,
    sourceLabel
  } from '#lib/playlists.ts';
  import { playlistCustomOrderAnnouncement, trackSortAnnouncement } from '#lib/announcements.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { playlistSortPrefs } from '#lib/stores/playlist-sort-prefs.svelte.ts';
  import { playlistSongs, playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { sharePlaylistTarget, shareSheet } from '#lib/stores/share-sheet.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { artistOf, titleOf, warmSearchCache } from '#lib/track-list-view.svelte.ts';
  import { createTrackSelection } from '#lib/track-selection.svelte.ts';
  import { scheduleUndoableToast } from '#lib/undo-toast.ts';
  import { cn } from '#lib/utils.ts';
  import { createPlaylistPagination } from './playlist-pagination.svelte.ts';
  import {
    applyPendingOrder,
    computePlaylistReorder,
    createPlaylistReorderQueue,
    formatPlaylistMoveAnnouncement,
    playlistReorderBounds,
    type PendingPlaylistOrder
  } from './playlist-reorder.ts';
  import { applyPlaylistTrackView } from './playlist-track-view.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  // A playlist's page (/playlists/[id]): the album page's shape — cover, name, Play / Shuffle — over
  // the songs in play order. A synced playlist lists its own tracks first, then "Added here"; only
  // the added ones can be removed here (the rest belong to the remote playlist). An imported playlist
  // follows nothing, so every song on it can go.
  type Props = { id: number };
  const { id }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  const initialUserId = untrack(() => page.data.user?.id);
  if (initialUserId) playlistSortPrefs.init(initialUserId);

  $effect(() => {
    const userId = page.data.user?.id;
    if (userId) playlistSortPrefs.init(userId);
  });

  $effect(() => {
    playlistsStore.revalidate();
    songsStore.revalidate();
    songsStore.startLive();
    return () => songsStore.stopLive();
  });

  let queryState = $state({ id: untrack(() => id), value: '' });
  const query = $derived(queryState.id === id ? queryState.value : '');
  function setQuery(next: string) {
    queryState = { id, value: next };
  }
  function clearSearch() {
    setQuery('');
  }

  const sortPref = $derived(playlistSortPrefs.get(id));
  const sortKey = $derived(sortPref.key);
  const sortDir = $derived(sortPref.dir);

  function setSortKey(next: PlaylistSortKey) {
    if (next === sortKey) return;
    const nextDir = defaultPlaylistSortDir(next);
    playlistSortPrefs.set(id, { key: next, dir: nextDir });
    liveAnnouncer.announce(
      next === 'custom'
        ? playlistCustomOrderAnnouncement()
        : trackSortAnnouncement(PLAYLIST_SORT_LABELS[next], nextDir),
      {
        politeness: 'polite',
        channel: 'playlist-sort'
      }
    );
  }

  function setSortDir(next: PlaylistSortDir) {
    if (sortKey === 'custom' || next === sortDir) return;
    playlistSortPrefs.set(id, { key: sortKey, dir: next });
    liveAnnouncer.announce(trackSortAnnouncement(PLAYLIST_SORT_LABELS[sortKey], next), {
      politeness: 'polite',
      channel: 'playlist-sort'
    });
  }

  function resetToCustomOrder() {
    clearSearch();
    playlistSortPrefs.set(id, { key: 'custom', dir: 'asc' });
    liveAnnouncer.announce(playlistCustomOrderAnnouncement(), {
      politeness: 'polite',
      channel: 'playlist-sort'
    });
  }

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
  const showPlaylistLoadError = $derived(
    !playlist && Boolean(playlistsStore.error) && !playlistsStore.hasLoaded
  );
  const isLoadingPlaylist = $derived(
    !playlist && !showPlaylistLoadError && (playlistsStore.isLoading || !playlistsStore.hasLoaded)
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
  const online = $derived(offlineStore.canMutate);
  const trackView = $derived(applyPlaylistTrackView(songs, { query, sortKey, sortDir }));
  const displayedSongs = $derived(trackView.songs);

  let bulkBar = $state<BulkTrackActionBar | undefined>(undefined);
  const selection = createTrackSelection({
    tracks: () => displayedSongs,
    onBeforeEscapeClear: () => bulkBar?.handoffOnDismiss()
  });
  $effect(() => {
    void id;
    untrack(() => selection.clear({ silent: true }));
  });

  const owner = $derived(playlist ? isPlaylistOwner(playlist) : false);
  const canEdit = $derived(playlist ? canEditTracks(playlist) : false);
  const collaborative = $derived(playlist ? isCollaborative(playlist) : false);
  const supportsCollaboration = $derived(playlist ? canCollaborate(playlist) : false);
  const heroAvatars = $derived.by(() => {
    if (!playlist || !supportsCollaboration) return [];
    const list: { key: string; label: string; isOwner: boolean }[] = [];
    const ownerName = playlist.ownerDisplayName ?? page.data.user?.displayName ?? 'Owner';
    list.push({
      key: 'owner',
      label: ownerName.trim() ? ownerName.trim()[0].toUpperCase() : 'O',
      isOwner: true
    });
    for (const collab of (playlist.collaborators ?? []).slice(0, 2)) {
      list.push({
        key: collab.userId,
        label: collab.displayName.trim() ? collab.displayName.trim()[0].toUpperCase() : '?',
        isOwner: false
      });
    }
    return list;
  });

  const canReorder = $derived(online && canEdit && trackView.canReorder && !selection.active);

  useSearchStatusAnnouncer({
    channel: 'playlist-detail-search',
    query: () => query,
    shown: () => displayedSongs.length,
    total: () => songs.length,
    singular: 'track',
    plural: 'tracks',
    loading: () => isLoadingPlaylist || isLoadingTracks,
    error: () => showPlaylistLoadError,
    enabled: () => Boolean(playlist && songs.length > 0)
  });

  const added = $derived(new Set(playlist?.addedSongIds ?? []));
  // Where "Added here" starts in a synced playlist (songs after it were added in MusicHoarder).
  // Hidden while a search query or non-custom sort is active.
  const firstAddedIndex = $derived(
    trackView.canReorder && playlist && isSynced(playlist)
      ? displayedSongs.findIndex((s) => added.has(s.id))
      : -1
  );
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
  // than mounting every row and its menu up front. Resets to page 1 on playlist/search/sort change.
  const pagination = createPlaylistPagination(() => `${id}\0${query}\0${sortKey}\0${sortDir}`);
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
  const visible = $derived(displayedSongs.slice(0, pagination.shown));
  const reorderBounds = $derived(
    playlistReorderBounds(playlist, displayedSongs, visible.length, canReorder)
  );
  const baseCanReorder = $derived(
    canEdit && playlistReorderBounds(playlist, songs, songs.length) !== null
  );

  // ── Reorder (drag & keyboard handle) ───────────────────────────────────────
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
  const reorder = createDragReorder({
    getScroller: () => scroller,
    onCommit: (from, to) => {
      if (!canReorder) return;
      const song = displayedSongs[from];
      if (song) moveRow(from, to, song);
    }
  });
  $effect(() => () => reorder.destroy());

  function moveRow(from: number, to: number, song: ApiSong, focusAttr?: 'data-playlist-handle') {
    const currentPlaylist = playlist;
    const bounds = reorderBounds;
    if (!currentPlaylist || !bounds) return;
    const computed = computePlaylistReorder(currentPlaylist, displayedSongs, from, to, bounds);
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
  // Each playlist remembers its own Shuffle, off until turned on.
  const shuffleScope = $derived(shuffleScopes.playlist(id));
  /**
   * Plays `list` from `from`, in the playlist's remembered shuffle state. Never pauses: every caller
   * is labelled Play, or is a tap. `shuffle` is Play's: shuffled, it starts at a random song.
   */
  function playQueue(list: ApiSong[], from = 0, shuffle?: boolean) {
    if (!playlist) return;
    void playerStore.startQueue(
      list.map((s) => toPlayerSong(s, artistOf(s))),
      from,
      { shuffle, source: { label: playlist.name, href: `/playlists/${id}`, shuffleScope } }
    );
  }
  /** Play: the currently displayed (filtered & sorted) list from the top, or random if shuffled. */
  function playAll() {
    if (displayedSongs.length === 0) return;
    playQueue(displayedSongs, 0, playerStore.shuffleFor(shuffleScope));
  }
  function activate(song: ApiSong, index: number) {
    if (compact) {
      activateTrack(song.id, () => playQueue(displayedSongs, index));
      return;
    }
    if (songDetail.isOpen && songDetail.target?.songId === song.id) songDetail.close();
    else songDetail.open(song.id, undefined, { play: () => playQueue(displayedSongs, index) });
  }

  type RowMenu = { openAt: (point: LongPressPoint) => void };
  const menus: Record<number, RowMenu | undefined> = {};

  // ── editing ─────────────────────────────────────────────────────────────────
  let addTracksOpen = $state(false);
  let editRulesOpen = $state(false);
  let renameOpen = $state(false);
  let deleteOpen = $state(false);
  let collaboratorsOpen = $state(false);
  let leaveOpen = $state(false);
  const smartPlaylist = $derived(playlist ? isSmart(playlist) : false);
  let heroTitleEl = $state<HTMLElement | null>(null);
  let tracksListEl = $state<HTMLUListElement | null>(null);
  let suppressRemoveAutoFocusSongId: number | null = null;

  function handleMenuCloseAutoFocus(songId: number, e: Event) {
    if (suppressRemoveAutoFocusSongId !== songId) return;
    e.preventDefault();
    suppressRemoveAutoFocusSongId = null;
  }

  function setPendingRemovals(keys: readonly string[], pending: boolean) {
    const next = new Set(pendingRemoval);
    for (const key of keys) {
      if (pending) next.add(key);
      else next.delete(key);
    }
    pendingRemoval = next;
  }

  const removableSelectedSongs = $derived.by(() => {
    if (!playlist || !canEdit || selection.count === 0) return [];
    const synced = isSynced(playlist);
    return selection.selectedSongs.filter((song) => !synced || added.has(song.id));
  });

  async function commitRemoveSongs(playlistId: number, targets: readonly ApiSong[]) {
    const pendingTargets = targets.filter((s) => pendingRemoval.has(removalKey(playlistId, s.id)));
    if (pendingTargets.length === 0) return;
    const keys = pendingTargets.map((s) => removalKey(playlistId, s.id));
    try {
      await playlistsStore.removeSongs(
        playlistId,
        pendingTargets.map((s) => s.id)
      );
    } catch (err) {
      toast.error(
        pendingTargets.length === 1
          ? `Couldn't remove “${titleOf(pendingTargets[0])}”`
          : `Couldn't remove ${pendingTargets.length.toLocaleString()} tracks`,
        {
          description: err instanceof Error ? err.message : undefined
        }
      );
    } finally {
      setPendingRemovals(keys, false);
    }
  }

  function removeSelectedSongs() {
    if (!playlist || !online || !canEdit) return;
    const targets = removableSelectedSongs.filter(
      (s) => !pendingRemoval.has(removalKey(playlist.id, s.id))
    );
    if (targets.length === 0) return;
    const playlistId = playlist.id;
    const playlistName = playlist.name;
    const keys = targets.map((s) => removalKey(playlistId, s.id));
    setPendingRemovals(keys, true);
    selection.clear({ silent: true });
    scheduleUndoableToast({
      message:
        targets.length === 1
          ? `Removed from ${playlistName}`
          : `Removed ${targets.length.toLocaleString()} tracks from ${playlistName}`,
      description: targets.length === 1 ? titleOf(targets[0]) : undefined,
      onUndo: () => {
        setPendingRemovals(keys, false);
      },
      onCommit: () => {
        void commitRemoveSongs(playlistId, targets);
      }
    });
  }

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
    const removedIndex = visible.findIndex((s) => s.id === song.id);
    suppressRemoveAutoFocusSongId = song.id;
    const handoff = captureListRemovalHandoff({
      containers: [tracksListEl, activeMenuContainer()],
      keys: visible.map((s) => s.id),
      removedIndex,
      resolveItem: (songId) =>
        tracksListEl?.querySelector<HTMLElement>(
          `li[data-playlist-song-id="${songId}"] button[aria-haspopup]`
        ) ??
        tracksListEl?.querySelector<HTMLElement>(
          `li[data-playlist-song-id="${songId}"] [data-row-main]`
        ),
      fallbacks: [() => heroTitleEl]
    });
    setPendingRemoval(key, true);
    void handoff.complete();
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

  const canSharePlaylist = $derived(
    owner && isAdmin(page.data.user) && songs.length > 0 && !smartPlaylist
  );

  function openShare() {
    if (!playlist) return;
    const target = sharePlaylistTarget({
      id: playlist.id,
      name: playlist.name,
      songs,
      subtitle: trackCountLabel(songs.length)
    });
    if (target) shareSheet.show(target);
  }

  async function saveDetails(name: string, description?: string) {
    if (!playlist) return;
    await playlistsStore.updateDetails(playlist.id, {
      name,
      description: description ?? ''
    });
  }

  async function uploadCover(file: File) {
    if (!playlist) return;
    await playlistsStore.uploadCover(playlist.id, file);
  }

  async function removeCover() {
    if (!playlist) return;
    await playlistsStore.removeCover(playlist.id);
  }

  function handlePlaylistSaved(result: PlaylistSaveResult) {
    if (result.metadataChanged) {
      toast.success('Updated playlist');
    } else if (result.coverAction === 'upload') {
      toast.success('Updated playlist cover');
    } else if (result.coverAction === 'remove') {
      toast.success('Removed playlist cover');
    }
  }

  async function saveSmartRules(name: string, rules: SmartPlaylistRules) {
    if (!playlist) return;
    await playlistsStore.updateSmartRules(playlist.id, rules, name);
    toast.success('Updated smart playlist rules');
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
  async function leaveIt() {
    if (!playlist) return;
    const name = playlist.name;
    try {
      await playlistsStore.leave(playlist.id);
      toast.success(`Left ${name}`);
      void tabMemory.goBack(
        tabMemory.backTarget(page.url, page.data.user) ?? { label: 'Playlists', href: '/playlists' }
      );
    } catch (err) {
      toast.error('Could not leave the playlist', {
        description: err instanceof Error ? err.message : undefined
      });
    }
  }

  const browserDownloadsEnabled = $derived(canBrowserDownload(page.data.user, online));
  let zipBusy = $state(false);
  let zipErrorPlaylistId = $state<number | null>(null);
  let exportBusy = $state<'m3u8' | 'csv' | null>(null);
  const zipError = $derived(playlist !== null && zipErrorPlaylistId === playlist.id);

  async function downloadPlaylistZip() {
    if (!playlist || zipBusy) return;
    const targetId = playlist.id;
    const targetName = playlist.name;
    zipBusy = true;
    if (zipErrorPlaylistId === targetId) zipErrorPlaylistId = null;
    try {
      const result = await downloadWithPreflight(getPlaylistDownloadUrl(targetId), {
        kind: 'playlist-zip',
        label: targetName,
        fallbackAction: {
          label: 'Export M3U8',
          onClick: () => void exportPlaylist('m3u8')
        },
        onRetry: () => void downloadPlaylistZip()
      });
      if (!result.ok) {
        zipErrorPlaylistId = targetId;
      }
    } finally {
      zipBusy = false;
    }
  }

  async function exportPlaylist(format: 'm3u8' | 'csv') {
    if (!playlist || exportBusy !== null) return;
    exportBusy = format;
    try {
      await downloadWithPreflight(getPlaylistExportUrl(playlist.id, format), {
        kind: 'playlist-export',
        label: `${playlist.name} (${format.toUpperCase()})`,
        onRetry: () => void exportPlaylist(format)
      });
    } finally {
      exportBusy = null;
    }
  }
</script>

<svelte:window onkeydown={(e) => void selection.handleKeydown(e)} />

{#snippet downloadButton()}
  {#if playlist}
    <DownloadButton
      collection={{
        id: `playlist:${playlist.id}`,
        title: playlist.name,
        subtitle: playlistKindLabel(playlist),
        artwork:
          resolvePlaylistCoverUrl(playlist.coverUrl) ??
          (songs[0] ? rowCoverUrlForSong(songs[0]) : null)
      }}
      {songs}
    />
    {#if !downloadsStore.available && browserDownloadsEnabled && songs.length > 0}
      <Button
        variant="gray"
        size="icon-lg"
        class={cn('size-11 shrink-0 rounded-full', zipError && 'ring-destructive/80 ring-2')}
        aria-label="Download {playlist.name} as ZIP"
        busy={zipBusy}
        title={
          zipBusy
            ? 'Checking ZIP…'
            : zipError
              ? 'Download ZIP (limit or server error)'
              : 'Download ZIP'
        }
        onclick={() => void downloadPlaylistZip()}
      >
        {#if zipBusy}
          <Loader2 class="size-5 animate-spin motion-reduce:animate-none" aria-hidden="true" />
        {:else}
          <ArrowDownToLine class="size-5" aria-hidden="true" />
        {/if}
      </Button>
    {/if}
  {/if}
{/snippet}

{#snippet moreItems(DropdownMenu: DropdownMenuModule)}
  {#if playlist && online}
    {#if canSharePlaylist}
      <DropdownMenu.Item onSelect={openShare}><Share /> Share…</DropdownMenu.Item>
    {/if}
    {#if supportsCollaboration}
      <DropdownMenu.Item onSelect={() => (collaboratorsOpen = true)}>
        <Users /> Collaborators…
      </DropdownMenu.Item>
    {/if}
    {#if smartPlaylist && owner}
      <DropdownMenu.Item onSelect={() => (editRulesOpen = true)}>
        <SlidersHorizontal /> Edit rules…
      </DropdownMenu.Item>
    {:else if canEdit}
      <DropdownMenu.Item onSelect={() => (addTracksOpen = true)}>
        <Plus /> Add tracks…
      </DropdownMenu.Item>
    {/if}
    {#if owner && !isSynced(playlist)}
      <DropdownMenu.Item onSelect={() => (renameOpen = true)}>
        <Pencil /> Edit details…
      </DropdownMenu.Item>
    {/if}
    {#if playlist.source?.url}
      <DropdownMenu.Item
        onSelect={() => window.open(playlist.source?.url ?? '', '_blank', 'noopener')}
      >
        <ExternalLink /> Open in {sourceLabel(playlist.source.type)}
      </DropdownMenu.Item>
    {/if}
    {#if browserDownloadsEnabled && songs.length > 0}
      <DropdownMenu.Separator />
      <DropdownMenu.Item onSelect={() => void downloadPlaylistZip()} disabled={zipBusy}>
        {#if zipBusy}
          <Loader2 class="animate-spin motion-reduce:animate-none" />
        {:else}
          <ArrowDownToLine />
        {/if}
        {zipBusy ? 'Checking ZIP…' : 'Download ZIP'}
      </DropdownMenu.Item>
      <DropdownMenu.Item
        onSelect={() => void exportPlaylist('m3u8')}
        disabled={exportBusy !== null}
      >
        {#if exportBusy === 'm3u8'}
          <Loader2 class="animate-spin motion-reduce:animate-none" />
        {:else}
          <FileText />
        {/if}
        {exportBusy === 'm3u8' ? 'Preparing M3U8…' : 'Export M3U8'}
      </DropdownMenu.Item>
      <DropdownMenu.Item onSelect={() => void exportPlaylist('csv')} disabled={exportBusy !== null}>
        {#if exportBusy === 'csv'}
          <Loader2 class="animate-spin motion-reduce:animate-none" />
        {:else}
          <FileSpreadsheet />
        {/if}
        {exportBusy === 'csv' ? 'Preparing CSV…' : 'Export CSV'}
      </DropdownMenu.Item>
    {/if}
    {#if owner && playlistsStore.canExport}
      <DropdownMenu.CheckboxItem
        checked={playlist.exportToLibrary}
        onCheckedChange={(on) => void setExport(on)}
      >
        <FolderDown /> Export to library
      </DropdownMenu.CheckboxItem>
    {/if}
    {#if owner && !isSynced(playlist)}
      <DropdownMenu.Separator />
      <DropdownMenu.Item variant="destructive" onSelect={() => (deleteOpen = true)}>
        <Trash2 /> Delete playlist…
      </DropdownMenu.Item>
    {:else if !owner}
      <DropdownMenu.Separator />
      <DropdownMenu.Item variant="destructive" onSelect={() => (leaveOpen = true)}>
        <LogOut /> Leave playlist…
      </DropdownMenu.Item>
    {/if}
  {/if}
{/snippet}

{#snippet songRow(song: ApiSong, index: number)}
  {@const unavailable = !offlineStore.canPlay(song.id)}
  {@const isLoaded = playerStore.currentSong?.id === song.id}
  {@const isChecked = selection.isSelected(song.id)}
  {@const selecting = selection.active}
  {@const isReorderable =
    !selecting &&
    reorderBounds !== null &&
    index >= reorderBounds.start &&
    index < reorderBounds.end}
  {@const dragging = reorder.activePos === index}
  {@const offset = reorder.offsetFor(index)}
  <li
    data-playlist-song-id={song.id}
    use:longpress={{
      onlongpress: (p) => menus[song.id]?.openAt(p),
      disabled: reorder.isDragging || selecting
    }}
    use:swipeRow={{
      side: 'leading',
      tone: 'primary',
      icon: ADD_TO_QUEUE_ICON,
      onswipe: () => queueSong(song),
      disabled: unavailable || reorder.isDragging || selecting
    }}
    oncontextmenu={(e) => {
      if (selecting) return;
      e.preventDefault();
      menus[song.id]?.openAt({ x: e.clientX, y: e.clientY });
    }}
    class={cn(
      'group has-[[data-row-main]:active]:bg-accent md:hover:bg-accent relative flex min-h-16 items-center pr-1 transition-colors duration-100 md:min-h-14 md:rounded-lg',
      unavailable && !selecting && 'cursor-default opacity-50 grayscale',
      isChecked && 'bg-primary/12 md:hover:bg-primary/12',
      dragging
        ? 'bg-background/95 z-10 rounded-lg shadow-lg backdrop-blur-xl'
        : reorder.isDragging && 'transition-transform duration-200 ease-out',
      !reorder.isDragging &&
        index < displayedSongs.length - 1 &&
        index + 1 !== firstAddedIndex &&
        "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[76px] after:h-(--hairline) after:content-[''] md:after:left-[68px]"
    )}
    style:transform={offset ? `translateY(${offset}px)` : undefined}
    {@attach dragging ? glassSurface({ ...panelGlass, blur: 4 }) : undefined}
  >
    {#if !compact && selecting}
      <TrackSelectionRowCheckbox
        {selection}
        songId={song.id}
        {index}
        label={titleOf(song)}
        class="ml-2 shrink-0"
      />
    {/if}
    <button
      type="button"
      data-row-main=""
      disabled={unavailable && !selecting}
      title={unavailable ? 'Not downloaded' : undefined}
      onclick={(e) => {
        if (selection.handleRowClick(song.id, index, e)) return;
        activate(song, index);
      }}
      aria-current={isLoaded ? 'true' : undefined}
      aria-pressed={selecting ? isChecked : undefined}
      class="focus-visible:ring-ring flex min-h-16 min-w-0 flex-1 items-center gap-3 pl-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:min-h-14 md:pl-2"
    >
      {#if compact && selecting}
        <TrackSelectionBadge checked={isChecked} />
      {/if}
      <TrackRowCover
        artist={artistOf(song)}
        title={song.album ?? titleOf(song)}
        coverUrl={rowCoverUrlForSong(song)}
        fallbackUrl={rowCoverFallbackForSong(song)}
        coverClass="md:size-10!"
        loaded={isLoaded}
        playing={playerStore.isPlaying}
      />
      <TrackRowText
        {song}
        loaded={isLoaded}
        opensPlayer={isLoaded && compact && !selecting}
        secondary={`${artistOf(song)}${song.album ? ` · ${song.album}` : ''}`}
      />
      {#if collaborative && playlist?.trackContributors?.[song.id]}
        <span
          data-track-contributor=""
          class="text-muted-foreground hidden shrink-0 text-xs sm:inline"
        >
          Added by {playlist.trackContributors[song.id].displayName}
        </span>
      {/if}
      <span class="text-muted-foreground hidden text-xs tabular-nums md:inline">
        {formatDuration(song.durationSeconds)}
      </span>
    </button>
    {#if !selecting}
      <TrackRowMenu
        bind:this={() => menus[song.id], (m) => (menus[song.id] = m)}
        {song}
        onplay={() => playQueue(displayedSongs, index)}
        onselect={() => selection.enterMode(song.id, index)}
        onremove={
          online && playlist && canEdit && (added.has(song.id) || !isSynced(playlist))
            ? () => void removeSong(song)
            : undefined
        }
        triggerProps={isReorderable ? { 'data-drag-ignore': '' } : undefined}
        onCloseAutoFocus={(e) => handleMenuCloseAutoFocus(song.id, e)}
      />
    {/if}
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
        onpointerdown={(e) => {
          if (reorderBounds) reorder.start(e, index, reorderBounds);
        }}
        onpointermove={reorder.move}
        onpointerup={reorder.end}
        onpointercancel={reorder.end}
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
    {#if showPlaylistLoadError}
      <LoadErrorState
        variant="empty"
        title="Couldn't load playlist"
        detail={playlistsStore.error}
        retrying={playlistsStore.isLoading}
        onRetry={() => playlistsStore.load()}
      />
    {:else if isLoadingPlaylist}
      <p
        role="status"
        class="text-subheadline text-muted-foreground flex items-center justify-center gap-2 py-16"
      >
        <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading playlist…
      </p>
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
  <div class="flex min-h-0 flex-1 flex-col overflow-hidden">
    <ScrollArea
      bind:viewportRef={scroller}
      data-mh-no-clearance={selection.active ? '' : undefined}
      class="min-h-0 flex-1"
    >
      <!-- No large title: the hero carries the name, and the bar's inline title fades in once it
         scrolls under the bar (the album page's pattern). -->
      <PageToolbarV2
        title={playlist.name}
        largeTitle={false}
        collapseAfter={heroTitleEl}
        back={desktopBack}
        more={online ? moreItems : undefined}
      >
        {#snippet actions()}
          {#if displayedSongs.length > 0}
            <TrackSelectionToggleButton {selection} {compact} />
          {/if}
          {#if smartPlaylist && owner}
            <Button
              variant="ghost"
              size="icon"
              disabled={!online}
              aria-label={online ? 'Edit rules' : 'Edit rules — Requires connection'}
              title={online ? 'Edit rules' : 'Requires connection'}
              onclick={() => (editRulesOpen = true)}
            >
              <SlidersHorizontal />
            </Button>
          {:else if canEdit}
            <Button
              variant="ghost"
              size="icon"
              disabled={!online}
              aria-label={online ? 'Add tracks' : 'Add tracks — Requires connection'}
              title={online ? 'Add tracks' : 'Requires connection'}
              onclick={() => (addTracksOpen = true)}
            >
              <Plus />
            </Button>
          {/if}
        {/snippet}
      </PageToolbarV2>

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
            tabindex="-1"
            class="text-title-2 md:text-title-1 focus-visible:ring-ring max-w-full rounded-sm text-balance focus-visible:ring-2 focus-visible:outline-hidden md:leading-tight"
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
          {#if playlist.description}
            <p
              data-playlist-description=""
              class="text-subheadline text-muted-foreground mt-1.5 max-w-prose whitespace-pre-line md:text-sm"
            >
              {playlist.description}
            </p>
          {/if}
          {#if missing}
            <p class="text-footnote text-muted-foreground">{missing}</p>
          {/if}
          {#if supportsCollaboration && (online || collaborative)}
            <div
              data-playlist-collaborators-cluster=""
              class="mt-3 flex flex-wrap items-center justify-center gap-2.5 md:justify-start"
            >
              {#if collaborative && heroAvatars.length > 0}
                <div class="flex -space-x-1.5" aria-hidden="true">
                  {#each heroAvatars as avatar (avatar.key)}
                    <span
                      class={cn(
                        'ring-background grid size-6 place-items-center rounded-full text-xs font-semibold ring-2',
                        avatar.isOwner
                          ? 'bg-primary text-primary-foreground'
                          : 'bg-muted text-foreground'
                      )}
                    >
                      {avatar.label}
                    </span>
                  {/each}
                </div>
              {/if}
              <Button
                type="button"
                variant="secondary"
                size="sm"
                class="h-8 gap-1.5 rounded-full px-3 text-xs font-medium"
                onclick={() => (collaboratorsOpen = true)}
              >
                <Users class="size-3.5" aria-hidden="true" />
                Collaborators
              </Button>
            </div>
          {/if}
          {#if songs.length > 0}
            <div class="mt-4 w-full md:w-auto">
              <PlaybackActionBar
                appearance={compact ? 'pill' : 'sm'}
                onplay={playAll}
                {shuffleScope}
                disabled={!displayedSongs.some((song) => offlineStore.canPlay(song.id))}
                trailing={downloadButton}
              />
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
              hint={
                playlist.missingCount > 0
                  ? offersMusicSources()
                    ? 'None of its tracks are in your library yet. They play here as the wishlist brings them in, or you can add tracks from your library now.'
                    : 'None of its tracks are in your library yet. You can add tracks from your library now.'
                  : 'Add tracks from your library to play them here.'
              }
              action={
                canEdit
                  ? {
                      label: 'Add tracks',
                      icon: Plus,
                      disabled: !online,
                      title: online ? undefined : 'Requires connection',
                      ariaLabel: online ? undefined : 'Add tracks — Requires connection',
                      onclick: () => (addTracksOpen = true)
                    }
                  : undefined
              }
            />
          {:else if smartPlaylist}
            <EmptyState
              icon={ListVideo}
              title="No matching tracks"
              hint="None of the tracks in your library match these rules yet. Edit the rules or add more music."
              action={
                owner
                  ? {
                      label: 'Edit rules',
                      icon: SlidersHorizontal,
                      disabled: !online,
                      title: online ? undefined : 'Requires connection',
                      ariaLabel: online ? undefined : 'Edit rules — Requires connection',
                      onclick: () => (editRulesOpen = true)
                    }
                  : undefined
              }
            />
          {:else}
            <EmptyState
              icon={ListVideo}
              title="This playlist is empty"
              hint={
                canEdit
                  ? 'Add tracks from your library to start building this playlist.'
                  : 'This playlist has no tracks yet.'
              }
              action={
                canEdit
                  ? {
                      label: 'Add tracks',
                      icon: Plus,
                      disabled: !online,
                      title: online ? undefined : 'Requires connection',
                      ariaLabel: online ? undefined : 'Add tracks — Requires connection',
                      onclick: () => (addTracksOpen = true)
                    }
                  : undefined
              }
            />
          {/if}
        {:else}
          <div
            data-playlist-controls=""
            class="flex flex-col gap-2 px-4 pb-3 sm:flex-row sm:items-center sm:justify-between md:px-2"
          >
            <SearchField
              bind:value={() => query, setQuery}
              label="Search playlist"
              placeholder="Find in playlist"
              class="w-full sm:max-w-xs"
              onfocus={() => warmSearchCache(songs)}
              onpointerdown={() => warmSearchCache(songs)}
            />
            <div class="flex items-center justify-between gap-2 sm:justify-end">
              {#if trackView.isFiltered}
                <span
                  data-playlist-match-count=""
                  class="text-footnote text-muted-foreground tabular-nums md:text-xs"
                >
                  {displayedSongs.length.toLocaleString()} of {songs.length.toLocaleString()}
                  {songs.length === 1 ? 'track' : 'tracks'}
                </span>
              {/if}
              <LazyDropdownMenu>
                {#snippet trigger({ props })}
                  <Button
                    {...props}
                    variant="ghost"
                    size="sm"
                    data-playlist-sort-trigger=""
                    aria-label={formatPlaylistSortAriaLabel(sortKey, sortDir)}
                    class="text-muted-foreground hover:text-foreground h-9 gap-1.5 rounded-full px-3 text-xs font-medium md:h-8"
                  >
                    <ArrowUpDown class="size-3.5 shrink-0" aria-hidden="true" />
                    <span>
                      {PLAYLIST_SORT_LABELS[sortKey]}{#if sortKey !== 'custom'}
                        {' '}<span aria-hidden="true">{sortDir === 'asc' ? '↑' : '↓'}</span>
                      {/if}
                    </span>
                  </Button>
                {/snippet}
                {#snippet content(DropdownMenu)}
                  <DropdownMenu.Content align="end" class="w-56">
                    <DropdownMenu.RadioGroup
                      value={sortKey}
                      onValueChange={(v) => {
                        if (isPlaylistSortKey(v)) setSortKey(v);
                      }}
                    >
                      <DropdownMenu.GroupHeading
                        class="text-muted-foreground px-2 py-1 text-xs font-medium"
                      >
                        Sort by
                      </DropdownMenu.GroupHeading>
                      {#each PLAYLIST_SORT_KEYS as key (key)}
                        <DropdownMenu.RadioItem value={key}>
                          {PLAYLIST_SORT_LABELS[key]}
                        </DropdownMenu.RadioItem>
                      {/each}
                    </DropdownMenu.RadioGroup>
                    {#if sortKey !== 'custom'}
                      <DropdownMenu.Separator />
                      <DropdownMenu.RadioGroup
                        value={sortDir}
                        onValueChange={(v) => {
                          if (isPlaylistSortDir(v)) setSortDir(v);
                        }}
                      >
                        <DropdownMenu.RadioItem value="asc">Ascending</DropdownMenu.RadioItem>
                        <DropdownMenu.RadioItem value="desc">Descending</DropdownMenu.RadioItem>
                      </DropdownMenu.RadioGroup>
                    {/if}
                  </DropdownMenu.Content>
                {/snippet}
              </LazyDropdownMenu>
            </div>
          </div>

          {#if online && !trackView.canReorder && baseCanReorder && displayedSongs.length > 0}
            <div
              data-playlist-reorder-paused=""
              class="text-footnote text-muted-foreground flex flex-wrap items-center justify-between gap-2 px-4 pb-2 md:px-2 md:text-xs"
            >
              <span>Reordering is available in Custom order.</span>
              <button
                type="button"
                onclick={resetToCustomOrder}
                class="text-primary focus-visible:ring-ring inline-flex min-h-8 items-center rounded-sm font-medium hover:underline focus-visible:ring-2 focus-visible:outline-hidden"
              >
                Reset to Custom order
              </button>
            </div>
          {/if}

          {#if displayedSongs.length === 0}
            <EmptyState
              role={null}
              icon={Search}
              title={`No results for “${query.trim()}”`}
              hint="Check the spelling or try another search."
              action={{ label: 'Clear search', onclick: clearSearch }}
            />
          {:else}
            <ul bind:this={tracksListEl} aria-label="Tracks">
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
            {#if visible.length < displayedSongs.length}
              <div bind:this={sentinel} class="h-px" aria-hidden="true"></div>
            {/if}
            {#if reorderBounds}
              <span id="mh-playlist-reorder-hint" class="sr-only">
                Use the up and down arrow keys to move it.
              </span>
            {/if}
          {/if}
        {/if}
      </div>
    </ScrollArea>

    <BulkTrackActionBar
      bind:this={bulkBar}
      {selection}
      totalCount={displayedSongs.length}
      removableCount={removableSelectedSongs.length}
      onRemove={canEdit ? removeSelectedSongs : undefined}
      fallbackFocus={() => heroTitleEl}
    />
  </div>

  {#if canEdit}
    <AddTracksSheet bind:open={addTracksOpen} {playlist} />
  {/if}

  {#if supportsCollaboration}
    <PlaylistCollaboratorsSheet
      bind:open={collaboratorsOpen}
      {playlist}
      {online}
      onleft={() => {
        void tabMemory.goBack(
          tabMemory.backTarget(page.url, page.data.user) ?? {
            label: 'Playlists',
            href: '/playlists'
          }
        );
      }}
    />
  {/if}

  {#if smartPlaylist}
    <SmartPlaylistBuilderSheet
      bind:open={editRulesOpen}
      title="Edit Smart Playlist"
      actionLabel="Save"
      initialName={playlist.name}
      initialRules={playlist.smartRules ?? null}
      onsubmit={saveSmartRules}
    />
  {/if}

  <PlaylistNameSheet
    bind:open={renameOpen}
    title="Edit Playlist"
    actionLabel="Save"
    initialName={playlist.name}
    allowDescription
    initialDescription={playlist.description ?? ''}
    coverUrl={playlist.coverUrl ?? null}
    onUploadCover={uploadCover}
    onRemoveCover={playlist.coverUrl ? removeCover : undefined}
    onsubmit={saveDetails}
    onSaved={handlePlaylistSaved}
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

  <AlertDialog.Root bind:open={leaveOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Leave “{playlist.name}”?</AlertDialog.Title>
        <AlertDialog.Description>
          You will lose access to this playlist. Any tracks you added will stay on the playlist for
          its owner and other collaborators.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action variant="destructive" onclick={() => void leaveIt()}>
          Leave playlist
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}
