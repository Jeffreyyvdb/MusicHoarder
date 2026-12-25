<script lang="ts">
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import type {
    ApiSong,
    EnrichmentDetail,
    UpdateSongMetadataResponse,
    UploadSongCoverResponse
  } from '#lib/api-client.ts';
  import { buildTrackEditInitial } from './edit-track-sheet-state.ts';

  type Props = {
    open?: boolean;
    isOwner: boolean;
    song: ApiSong | null;
    detail?: Pick<EnrichmentDetail, 'current'> | null;
    /** Opened from inside Now Playing: stacks above it (z-70) in its dark media appearance. */
    nested?: boolean;
    onsaved?: (result: {
      metadata?: UpdateSongMetadataResponse;
      cover?: UploadSongCoverResponse;
    }) => void;
  };

  let {
    open = $bindable(false),
    isOwner,
    song,
    detail = null,
    nested = false,
    onsaved
  }: Props = $props();
</script>

{#if isOwner && song}
  <LazyOverlay
    active={open}
    load={() => import('#lib/components/v2/EditTrackSheet.svelte')}
    onError={() => (open = false)}
  >
    {#snippet children(EditTrackSheetView)}
      <EditTrackSheetView
        bind:open
        {nested}
        songId={song.id}
        initial={buildTrackEditInitial(song, detail)}
        {onsaved}
      />
    {/snippet}
  </LazyOverlay>
{/if}
