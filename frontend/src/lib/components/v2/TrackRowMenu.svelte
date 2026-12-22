<script lang="ts">
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    ArrowDownToLine,
    ChevronDown,
    ChevronsUp,
    ChevronUp,
    Disc3,
    Flag,
    Heart,
    HeartOff,
    History,
    Info,
    ListEnd,
    ListMinus,
    ListPlus,
    ListStart,
    Mic2,
    Play,
    Send,
    Share,
    Trash2,
    UsersRound
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import RemoveDownloadDialog from '#lib/components/v2/RemoveDownloadDialog.svelte';
  import { RowActionMenuShell, type RowAction } from '#lib/components/ui/row-action-menu/index.ts';
  import { albumKeyForSong, type ApiSong } from '#lib/api-client.ts';
  import { can, isAdmin } from '#lib/auth/capabilities.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import { findShareLink, shareLink, type ShareLink } from '#lib/share-links.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { sendTo, sendToSong } from '#lib/stores/send-to.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { artistOf, titleOf } from '#lib/track-list-view.svelte.ts';
  import { queueSong } from '#lib/queue/queue-actions.ts';

  // The one action set for a song wherever it is listed — Tracks rows, album tracklists, the
  // Overview's favourites, an artist's songs — behind a visible ⋯ button and, on the row, a
  // touch-and-hold / right-click twin (the row calls `openAt`). A menu at md+, a bottom sheet on a
  // phone, both drawn from the one `groups` list below. iOS context-menu rules: at most
  // three groups by frequency, unavailable items hidden rather than disabled, destructive last.
  //   1. Play · Play next · Add to queue (a row's swipe right is the twin of the last)
  //   2. Add to / Remove from favourites · Add to playlist… · Download (iPhone app) · Go to album ·
  //      Go to artist
  //   3. Song info · Share link… · Send to… · Share with a friend… · View timeline
  // and, in the destructive group at the bottom: Remove from playlist (on a playlist's own page),
  // Remove download (iPhone app, when downloaded/queued/failed), and, for the owner on a track
  // MusicHoarder downloaded, Report wrong download… (it removes the track).
  type Props = {
    song: ApiSong;
    /**
     * Plays the list this row belongs to, starting at it. The caller owns the queue, and must
     * start it with `playerStore.startQueue`: an item called Play never pauses.
     */
    onplay: () => void;
    /** The album the Now Playing sheet should page through for Song info. */
    albumKey?: string;
    /** Off on the album's own page, where "Go to album" would go nowhere. */
    showAlbum?: boolean;
    /** Off on the artist's own view. */
    showArtist?: boolean;
    /** On a playlist's page, for a song added there: removes it from that playlist. */
    onremove?: () => void;
    /** On a playlist's page: moves this row up one position within its reorderable section. */
    onmoveup?: () => void;
    /** On a playlist's page: moves this row down one position within its reorderable section. */
    onmovedown?: () => void;
    /** On a playlist's page: moves this row to the top of its reorderable section. */
    onmovetotop?: () => void;
    /** Extra attributes forwarded to the ⋯ trigger (e.g. `data-playlist-menu`, `data-drag-ignore`). */
    triggerProps?: Record<string, unknown>;
    /** Forwarded to `RowActionMenuShell` for custom focus return on close. */
    onCloseAutoFocus?: (e: Event) => void;
    /** Classes for the ⋯ trigger (a desktop row hides it until hover). */
    class?: string;
  };

  const {
    song,
    onplay,
    albumKey,
    showAlbum = true,
    showArtist = true,
    onremove,
    onmoveup,
    onmovedown,
    onmovetotop,
    triggerProps,
    onCloseAutoFocus,
    class: className
  }: Props = $props();

  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  // Public links and grants are the library owner's to hand out; neither exists for someone
  // else's rows.
  const canShare = $derived(admin);
  const canShareWithPeople = $derived(admin && can(user, 'ManageOwnShares'));
  // Only a download can be reported and removed: a file from the owner's own music folder is never
  // deleted by MusicHoarder, so the server would refuse it.
  const canReport = $derived(admin && song.originKind === 'Downloaded');

  const title = $derived(titleOf(song));
  const isLiked = $derived(Boolean(songsStore.likedAtOf(song)));
  const albumHref = $derived(
    song.album ? `/library?album=${encodeURIComponent(albumKeyForSong(song))}` : null
  );
  const artistHref = $derived(`/library?artist=${encodeURIComponent(artistOf(song))}`);

  let shell: RowActionMenuShell | undefined;

  /** Open the menu at a point — the row's long-press and right-click. */
  export function openAt(point: LongPressPoint) {
    shell?.openAt(point);
  }

  // ── Share link… ───────────────────────────────────────────────────────────────
  // Opening the menu only LOOKS for a link this song already has (see share-links.ts): minting on
  // open published a public link every time an admin opened a menu for anything else. With a link
  // in hand, Share link… opens the share sheet straight from the tap; without one it mints then.
  let known = $state<{ id: number; link: ShareLink | null } | null>(null);

  function lookUpShare() {
    if (!canShare || known?.id === song.id) return;
    const id = song.id;
    void findShareLink([id], 'song').then((link) => {
      if (song.id === id) known = { id, link };
    });
  }

  function share() {
    shareLink({ known: known?.id === song.id ? known.link : null, songId: song.id, scope: 'song' });
    // Whatever happens next, a link exists afterwards: look again on the next open.
    known = null;
  }

  // ── the rest ───────────────────────────────────────────────────────────────
  // Loaded and mounted on first use via LazyOverlay (kept mounted afterwards so close animations
  // and focus restoration stay intact; resets on chunk load failure so retry works).
  let friendsOpen = $state(false);
  function openFriends() {
    friendsOpen = true;
  }

  let playlistOpen = $state(false);
  function openAddToPlaylist() {
    playlistOpen = true;
  }

  let reportOpen = $state(false);
  function openReport() {
    reportOpen = true;
  }

  let removeDownloadMounted = $state(false);
  let removeDownloadOpen = $state(false);
  function openRemoveDownload() {
    removeDownloadMounted = true;
    removeDownloadOpen = true;
  }

  async function toggleLike() {
    try {
      await songsStore.toggleLike(song.id);
    } catch (err) {
      toast.error('Could not update favourites', {
        description: err instanceof Error ? err.message : undefined
      });
    }
  }

  async function keepDownload() {
    try {
      await downloadsStore.keepSong(song);
      const waitsForWifi = downloadsStore.library.waitsForWifi;
      toast(waitsForWifi ? `Queued ${title}` : `Downloading ${title}`, {
        description: waitsForWifi
          ? 'Waiting for Wi-Fi to download.'
          : `${formatBytesShort(downloadsStore.sizeOf([song]))}, over Wi-Fi only.`
      });
    } catch {
      toast.error('Couldn’t change your downloads');
    }
  }

  async function confirmRemoveDownload() {
    try {
      await downloadsStore.removeSong(song.id);
    } catch {
      toast.error('Couldn’t change your downloads');
    }
  }

  // Song info opens the Now Playing sheet on its info page rather than the player.
  function songInfo() {
    songDetail.open(song.id, albumKey, { mode: 'info' });
  }

  let suppressAutoFocus = false;

  function runMove(action: () => void) {
    // Let the caller return focus to the moved row's menu trigger instead of bits-ui
    // restoring focus to the pre-move DOM position.
    suppressAutoFocus = true;
    action();
  }

  function handleCloseAutoFocus(e: Event) {
    if (suppressAutoFocus) {
      e.preventDefault();
      suppressAutoFocus = false;
      return;
    }
    onCloseAutoFocus?.(e);
  }

  // Read only once the menu or sheet is open, so a row that is never opened never builds it.
  const groups = $derived.by((): RowAction[][] => {
    const playback: RowAction[] = [
      { label: 'Play', icon: Play, run: onplay },
      { label: 'Play next', icon: ListStart, run: () => queueSong(song, 'next') },
      { label: 'Add to queue', icon: ListEnd, run: () => queueSong(song, 'last') }
    ];
    const library: RowAction[] = [
      isLiked
        ? { label: 'Remove from favourites', icon: HeartOff, run: toggleLike }
        : { label: 'Add to favourites', icon: Heart, run: toggleLike },
      { label: 'Add to playlist…', icon: ListPlus, run: openAddToPlaylist }
    ];
    const download = downloadsStore.available ? downloadsStore.stateOf(song.id) : null;
    if (downloadsStore.available && (download === null || download === 'failed')) {
      library.push({
        label: download ? 'Try download again' : 'Download',
        icon: ArrowDownToLine,
        run: () => void keepDownload()
      });
    }
    if (showAlbum && albumHref) {
      const href = albumHref;
      library.push({ label: 'Go to album', icon: Disc3, run: () => void goto(href) });
    }
    if (showArtist) {
      library.push({ label: 'Go to artist', icon: Mic2, run: () => void goto(artistHref) });
    }
    const about: RowAction[] = [{ label: 'Song info', icon: Info, run: songInfo }];
    if (canShare) {
      about.push(
        { label: 'Share link…', icon: Share, run: share },
        { label: 'Send to…', icon: Send, run: () => sendTo.show(sendToSong(song)) }
      );
    }
    if (canShareWithPeople && song.album) {
      about.push({ label: 'Share with a friend…', icon: UsersRound, run: openFriends });
    }
    if (admin) {
      about.push({
        label: 'View timeline',
        icon: History,
        run: () => void goto(`/track/${song.id}`)
      });
    }
    const reorder: RowAction[] = [];
    if (onmoveup) {
      reorder.push({ label: 'Move up', icon: ChevronUp, run: () => runMove(onmoveup) });
    }
    if (onmovedown) {
      reorder.push({ label: 'Move down', icon: ChevronDown, run: () => runMove(onmovedown) });
    }
    if (onmovetotop) {
      reorder.push({ label: 'Move to top', icon: ChevronsUp, run: () => runMove(onmovetotop) });
    }
    const removal: RowAction[] = [];
    if (onremove) {
      removal.push({
        label: 'Remove from playlist',
        icon: ListMinus,
        run: onremove,
        destructive: true
      });
    }
    if (download) {
      removal.push({
        label: 'Remove download',
        icon: Trash2,
        run: openRemoveDownload,
        destructive: true
      });
    }
    if (canReport) {
      removal.push({
        label: 'Report wrong download…',
        icon: Flag,
        run: openReport,
        destructive: true
      });
    }
    return [playback, library, about, reorder, removal].filter((group) => group.length > 0);
  });
</script>

<RowActionMenuShell
  bind:this={shell}
  {groups}
  triggerLabel="More for {title}"
  triggerClass={className}
  {triggerProps}
  sheetTitle={title}
  sheetDescription={[artistOf(song), song.album].filter(Boolean).join(' · ')}
  onOpenChange={(next) => {
    if (next) lookUpShare();
  }}
  onCloseAutoFocus={handleCloseAutoFocus}
/>

{#if downloadsStore.available && removeDownloadMounted}
  <RemoveDownloadDialog
    bind:open={removeDownloadOpen}
    songId={song.id}
    songTitle={title}
    onconfirm={confirmRemoveDownload}
  />
{/if}

<LazyOverlay
  active={playlistOpen}
  load={() => import('#lib/components/v2/AddToPlaylistSheet.svelte')}
  onError={() => (playlistOpen = false)}
>
  {#snippet children(AddToPlaylistSheetView)}
    <AddToPlaylistSheetView bind:open={playlistOpen} songIds={[song.id]} label={title} />
  {/snippet}
</LazyOverlay>

<LazyOverlay
  active={reportOpen}
  load={() => import('#lib/components/v2/ReportDownloadSheet.svelte')}
  onError={() => (reportOpen = false)}
>
  {#snippet children(ReportDownloadSheetView)}
    <ReportDownloadSheetView bind:open={reportOpen} songId={song.id} label={title} />
  {/snippet}
</LazyOverlay>

{#if song.album}
  {@const albumName = song.album}
  <!-- Grants are per album (or wider), so sharing a song with someone shares its album; the sheet
       names the album it is about to share. -->
  <LazyOverlay
    active={friendsOpen}
    load={() => import('#lib/components/file-browser/ShareWithFriendDialog.svelte')}
    onError={() => (friendsOpen = false)}
  >
    {#snippet children(ShareWithFriendDialogView)}
      <ShareWithFriendDialogView
        bind:open={friendsOpen}
        artist={(song.albumArtist ?? song.artist ?? '').trim() || artistOf(song)}
        album={albumName}
      />
    {/snippet}
  </LazyOverlay>
{/if}
