<script lang="ts">
  import { page } from '$app/state';
  import { ListEnd, ListStart, Play, Plus } from '@lucide/svelte';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import { RowActionMenuShell, type RowAction } from '#lib/components/ui/row-action-menu/index.ts';
  import type { CatalogTrack } from '#lib/api-client.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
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

  export function openAt(point: LongPressPoint) {
    shell?.openAt(point);
  }

  const groups = $derived.by((): RowAction[][] => {
    const playback: RowAction[] = [
      { label: 'Play', icon: Play, run: onplay },
      { label: 'Play next', icon: ListStart, run: () => queuePlayerSong(entry, 'next') },
      { label: 'Add to queue', icon: ListEnd, run: () => queuePlayerSong(entry, 'last') }
    ];
    const library: RowAction[] =
      canRequestMusic(page.data.user) && catalogAdds.canAdd(track)
        ? [{ label: 'Add to library', icon: Plus, run: () => void catalogAdds.add(track) }]
        : [];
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
