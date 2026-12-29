<script lang="ts">
  import { page } from '$app/state';
  import {
    Disc3,
    Heart,
    HeartOff,
    ListEnd,
    ListPlus,
    ListStart,
    Mic2,
    Play,
    Plus
  } from '@lucide/svelte';
  import { goto } from '$app/navigation';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import { RowActionMenuShell, type RowAction } from '#lib/components/ui/row-action-menu/index.ts';
  import type { CatalogTrack } from '#lib/api-client.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { isCatalogLiked, toggleCatalogLike } from '#lib/catalog-library.ts';
  import { queuePlayerSong } from '#lib/queue/queue-actions.ts';
  import type { PlayerSong } from '#lib/stores/player.svelte.ts';

  type Props = {
    track: CatalogTrack;
    entry: PlayerSong;
    /** Plays the list this row belongs to, starting at it. */
    onplay: () => void;
  };
  const { track, entry, onplay }: Props = $props();

  let shell: RowActionMenuShell | undefined;
  let playlistOpen = $state(false);

  export function openAt(point: LongPressPoint) {
    shell?.openAt(point);
  }

  const groups = $derived.by((): RowAction[][] => {
    const playback: RowAction[] = [
      { label: 'Play', icon: Play, run: onplay },
      { label: 'Play next', icon: ListStart, run: () => queuePlayerSong(entry, 'next') },
      { label: 'Add to queue', icon: ListEnd, run: () => queuePlayerSong(entry, 'last') }
    ];
    const library: RowAction[] = [];
    if (canRequestMusic(page.data.user)) {
      if (catalogAdds.canAdd(track))
        library.push({
          label: 'Add to library',
          icon: Plus,
          run: () => void catalogAdds.add(track)
        });
      library.push(
        isCatalogLiked(track)
          ? {
              label: 'Remove from favourites',
              icon: HeartOff,
              run: () => void toggleCatalogLike(track)
            }
          : { label: 'Add to favourites', icon: Heart, run: () => void toggleCatalogLike(track) },
        { label: 'Add to playlist…', icon: ListPlus, run: () => (playlistOpen = true) }
      );
    }
    const { albumId, artistId } = track;
    if (albumId && page.url.pathname !== `/catalog/album/${albumId}`)
      library.push({
        label: 'Go to album',
        icon: Disc3,
        run: () => void goto(`/catalog/album/${albumId}`)
      });
    if (artistId && page.url.pathname !== `/catalog/artist/${artistId}`)
      library.push({
        label: 'Go to artist',
        icon: Mic2,
        run: () => void goto(`/catalog/artist/${artistId}`)
      });
    return [playback, library].filter((group) => group.length > 0);
  });
</script>

<RowActionMenuShell
  bind:this={shell}
  {groups}
  triggerLabel="More for {track.title}"
  sheetTitle={track.title}
  sheetDescription={[track.artist, track.album].filter(Boolean).join(' · ')}
/>

<LazyOverlay
  active={playlistOpen}
  load={() => import('#lib/components/v2/AddToPlaylistSheet.svelte')}
  onError={() => (playlistOpen = false)}
>
  {#snippet children(AddToPlaylistSheetView)}
    <AddToPlaylistSheetView bind:open={playlistOpen} catalogTrack={track} label={track.title} />
  {/snippet}
</LazyOverlay>
