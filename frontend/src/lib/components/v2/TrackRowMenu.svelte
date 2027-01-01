<script lang="ts">
  import { toggleLikeWithToast } from '#lib/library/toggle-like.ts';
  import { setRatingWithToast } from '#lib/library/set-rating.ts';
  import { ratingPrefs } from '#lib/stores/rating-prefs.svelte.ts';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    ArrowDownToLine,
    CheckSquare,
    Disc3,
    Flag,
    Heart,
    HeartOff,
    Info,
    ListEnd,
    ListMinus,
    ListPlus,
    ListStart,
    Loader2,
    Mic2,
    Play,
    Share,
    Trash2
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import { RowActionMenuShell, type RowAction } from '#lib/components/ui/row-action-menu/index.ts';
  import { StarRating } from '#lib/components/ui/star-rating/index.ts';
  import { albumKeyForSong, type ApiSong } from '#lib/api/songs.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { canBrowserDownload, downloadWithPreflight } from '#lib/browser-download.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import { getSongDownloadUrl } from '#lib/media-urls.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { shareSheet, shareSongTarget } from '#lib/stores/share-sheet.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { artistOf, titleOf } from '#lib/track-list-view.svelte.ts';
  import { queueSong } from '#lib/queue/queue-actions.ts';
  import { songFixes } from '#lib/library/song-fixes.ts';

  // The one action set for a song wherever it is listed — Tracks rows, album tracklists, the
  // Overview's favourites, an artist's songs — behind a visible ⋯ button and, on the row, a
  // touch-and-hold / right-click twin (the row calls `openAt`). A menu at md+, a bottom sheet on a
  // phone, both drawn from the one `groups` list below. iOS context-menu rules: at most
  // three groups by frequency, unavailable items hidden rather than disabled, destructive last.
  //   1. Play · Play next · Add to queue (a row's swipe right is the twin of the last)
  //   2. Add to / Remove from favourites · Add to playlist… · Download (iPhone app) · Go to album ·
  //      Go to artist
  //   3. Song info · Share… · Remove from playlist (playlist page) · Remove download (iPhone app,
  //      when downloaded/queued/failed) · Report wrong download… (a downloaded track of your own) ·
  //      Remove from library… (a member's own song)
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
    /** Enters multi-select mode with this track selected. */
    onselect?: () => void;
    /** Extra attributes forwarded to the ⋯ trigger (e.g. `data-drag-ignore`). */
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
    onselect,
    triggerProps,
    onCloseAutoFocus,
    class: className
  }: Props = $props();

  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  // Public links and grants are the library owner's to hand out; neither exists for someone
  // else's rows.
  const canShare = $derived(admin);
  const fixes = $derived(songFixes(user, song));

  const title = $derived(titleOf(song));
  const isLiked = $derived(Boolean(songsStore.likedAtOf(song)));
  const rating = $derived(songsStore.ratingOf(song));
  const online = $derived(offlineStore.canMutate);
  const albumHref = $derived(
    song.album ? `/library?album=${encodeURIComponent(albumKeyForSong(song))}` : null
  );
  const artistHref = $derived(`/library?artist=${encodeURIComponent(artistOf(song))}`);

  let shell: RowActionMenuShell | undefined;

  /** Open the menu at a point — the row's long-press and right-click. */
  export function openAt(point: LongPressPoint) {
    shell?.openAt(point);
  }

  // ── overlays ───────────────────────────────────────────────────────────────
  // Loaded and mounted on first use via LazyOverlay (kept mounted afterwards so close animations
  // and focus restoration stay intact; resets on chunk load failure so retry works).
  let playlistOpen = $state(false);
  let reportOpen = $state(false);
  let removeSongOpen = $state(false);
  let removeDownloadOpen = $state(false);
  let downloadingFile = $state(false);

  async function downloadTrackFile() {
    if (downloadingFile) return;
    downloadingFile = true;
    try {
      await downloadWithPreflight(getSongDownloadUrl(song.id), {
        kind: 'song',
        label: title,
        onRetry: () => void downloadTrackFile()
      });
    } finally {
      downloadingFile = false;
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

  // Read only once the menu or sheet is open, so a row that is never opened never builds it.
  const groups = $derived.by((): RowAction[][] => {
    const online = offlineStore.canMutate;
    const playback: RowAction[] = [
      { label: 'Play', icon: Play, run: onplay },
      { label: 'Play next', icon: ListStart, run: () => queueSong(song, 'next') },
      { label: 'Add to queue', icon: ListEnd, run: () => queueSong(song, 'last') }
    ];
    const library: RowAction[] = [];
    if (online) {
      library.push(
        isLiked
          ? {
              label: 'Remove from favourites',
              icon: HeartOff,
              run: () => toggleLikeWithToast(song.id)
            }
          : { label: 'Add to favourites', icon: Heart, run: () => toggleLikeWithToast(song.id) },
        { label: 'Add to playlist…', icon: ListPlus, run: () => (playlistOpen = true) }
      );
    }
    const download = downloadsStore.available ? downloadsStore.stateOf(song.id) : null;
    if (downloadsStore.available && online && (download === null || download === 'failed')) {
      library.push({
        label: download ? 'Try download again' : 'Download',
        icon: ArrowDownToLine,
        run: () => void keepDownload()
      });
    } else if (!downloadsStore.available && canBrowserDownload(user, online)) {
      library.push({
        label: downloadingFile ? 'Checking download…' : 'Download file',
        icon: downloadingFile ? Loader2 : ArrowDownToLine,
        disabled: downloadingFile,
        busy: downloadingFile,
        run: () => void downloadTrackFile()
      });
    }
    if (showAlbum && albumHref) {
      const href = albumHref;
      library.push({ label: 'Go to album', icon: Disc3, run: () => void goto(href) });
    }
    if (showArtist) {
      library.push({ label: 'Go to artist', icon: Mic2, run: () => void goto(artistHref) });
    }
    if (onselect) {
      library.push({ label: 'Select tracks', icon: CheckSquare, run: onselect });
    }
    const about: RowAction[] = [{ label: 'Song info', icon: Info, run: songInfo }];
    if (online && canShare) {
      about.push({
        label: 'Share…',
        icon: Share,
        run: () => shareSheet.show(shareSongTarget(song))
      });
    }
    if (online && onremove) {
      about.push({
        label: 'Remove from playlist',
        icon: ListMinus,
        run: onremove,
        destructive: true
      });
    }
    if (download) {
      about.push({
        label: 'Remove download',
        icon: Trash2,
        run: () => (removeDownloadOpen = true),
        destructive: true
      });
    }
    if (online && fixes.report) {
      about.push({
        label: 'Report wrong download…',
        icon: Flag,
        run: () => (reportOpen = true),
        destructive: true
      });
    }
    if (online && fixes.remove) {
      about.push({
        label: 'Remove from library…',
        icon: Trash2,
        run: () => (removeSongOpen = true),
        destructive: true
      });
    }
    return (offlineStore.canPlay(song.id) ? [playback, library, about] : [library, about]).filter(
      (group) => group.length > 0
    );
  });
</script>

{#snippet ratingHeader()}
  <div class="flex items-center justify-between gap-3 px-3 py-2 md:px-2.5 md:py-1.5">
    <span class="text-muted-foreground text-xs font-medium">Rate track</span>
    <StarRating
      value={rating}
      size="sm"
      label="Rate {title}"
      onchange={(next) => void setRatingWithToast(song.id, next)}
    />
  </div>
{/snippet}

<RowActionMenuShell
  bind:this={shell}
  {groups}
  header={online && ratingPrefs.enabled ? ratingHeader : undefined}
  triggerLabel="More for {title}"
  triggerClass={className}
  {triggerProps}
  sheetTitle={title}
  sheetDescription={[artistOf(song), song.album].filter(Boolean).join(' · ')}
  {onCloseAutoFocus}
/>

{#if downloadsStore.available}
  <LazyOverlay
    active={removeDownloadOpen}
    load={() => import('#lib/components/v2/RemoveDownloadDialog.svelte')}
    onError={() => (removeDownloadOpen = false)}
  >
    {#snippet children(RemoveDownloadDialogView)}
      <RemoveDownloadDialogView
        bind:open={removeDownloadOpen}
        songId={song.id}
        songTitle={title}
        onconfirm={confirmRemoveDownload}
      />
    {/snippet}
  </LazyOverlay>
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

<LazyOverlay
  active={removeSongOpen}
  load={() => import('#lib/components/v2/RemoveSongDialog.svelte')}
  onError={() => (removeSongOpen = false)}
>
  {#snippet children(RemoveSongDialogView)}
    <RemoveSongDialogView bind:open={removeSongOpen} songId={song.id} label={title} />
  {/snippet}
</LazyOverlay>
