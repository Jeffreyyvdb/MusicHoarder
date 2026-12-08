<script lang="ts">
  import { CircleCheck } from '@lucide/svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { swipeRow } from '#lib/actions/swipe-row.ts';
  import CatalogTrackMenu from '#lib/components/catalog/CatalogTrackMenu.svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import type { ApiSong, CatalogTrack } from '#lib/api-client.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { ownedSong } from '#lib/catalog-match.ts';
  import { formatDuration } from '#lib/formatters.ts';
  import { ADD_TO_QUEUE_ICON, queuePlayerSong } from '#lib/queue/queue-actions.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    id?: string;
    tracks: readonly CatalogTrack[];
    entries: readonly PlayerSong[];
    owned: ReadonlyMap<string, ApiSong>;
    albumArtist?: string;
    label: string;
    onplay: (index: number) => void;
  };
  const { id, tracks, entries, owned, albumArtist, label, onplay }: Props = $props();

  const numbered = $derived(albumArtist !== undefined);

  type RowMenu = { openAt: (point: LongPressPoint) => void };
  const menus: Record<string, RowMenu | undefined> = {};

  function statusOf(track: CatalogTrack, song: ApiSong | undefined): string | null {
    return song ? 'In library' : catalogAdds.labelOf(track);
  }
</script>

<ol {id} aria-label={label}>
  {#each tracks as track, index (track.deezerId)}
    {@const entry = entries[index]}
    {@const song = ownedSong(owned, track)}
    {@const isLoaded = playerStore.currentSong?.id === entry.id}
    {@const isLoading = playerStore.loadingSong?.id === entry.id}
    {@const status = statusOf(track, song)}
    {@const artist = numbered && track.artist === albumArtist ? null : track.artist}
    <li
      use:longpress={{ onlongpress: (p) => menus[track.deezerId]?.openAt(p) }}
      use:swipeRow={{
        side: 'leading',
        tone: 'primary',
        icon: ADD_TO_QUEUE_ICON,
        onswipe: () => queuePlayerSong(entry)
      }}
      oncontextmenu={(e) => {
        e.preventDefault();
        menus[track.deezerId]?.openAt({ x: e.clientX, y: e.clientY });
      }}
      class={cn(
        'has-[[data-row-main]:active]:bg-accent md:hover:bg-accent relative flex min-h-14 items-center pr-1 transition-colors duration-100 md:rounded-lg',
        index < tracks.length - 1 &&
          "after:bg-separator after:absolute after:right-0 after:bottom-0 after:h-(--hairline) after:content-['']",
        numbered
          ? 'after:left-[60px] md:after:left-[52px]'
          : 'after:left-[76px] md:after:left-[68px]'
      )}
    >
      <button
        type="button"
        data-row-main=""
        onclick={() => activateTrack(entry.id, () => onplay(index))}
        aria-current={isLoaded ? 'true' : undefined}
        class="focus-visible:ring-ring flex min-h-14 min-w-0 flex-1 items-center gap-3 py-2 pl-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:pl-2"
      >
        {#if numbered}
          <span
            class="text-body text-muted-foreground grid w-8 shrink-0 place-items-center tabular-nums md:text-sm"
          >
            {#if isLoading}
              <Spinner class="size-4" />
            {:else if isLoaded}
              <span
                class={cn('mh-eq text-primary', playerStore.isPlaying && 'is-playing')}
                aria-hidden="true"
              >
                <i></i><i></i><i></i>
              </span>
            {:else}
              {track.position ?? index + 1}
            {/if}
          </span>
        {:else}
          <span class="relative shrink-0">
            <Cover
              artist={track.artist}
              title={track.album ?? track.title}
              coverUrl={track.coverUrl}
              size={48}
              corner={6}
              caption={false}
              dprCap={3}
              class="md:size-10!"
            />
            {#if isLoading || isLoaded}
              <span
                class="absolute inset-0 grid place-items-center rounded-[6px] bg-black/45 text-white"
                aria-hidden="true"
              >
                {#if isLoading}
                  <Spinner class="size-4" />
                {:else}
                  <span class={cn('mh-eq', playerStore.isPlaying && 'is-playing')}>
                    <i></i><i></i><i></i>
                  </span>
                {/if}
              </span>
            {/if}
          </span>
        {/if}
        <span class="flex min-w-0 flex-1 flex-col">
          <span class="flex min-w-0 items-center gap-1.5">
            <span class={cn('text-body truncate md:text-sm', isLoaded && 'text-primary')}>
              {#if isLoaded}<span class="sr-only">Now playing, </span>{/if}{track.title}
            </span>
            {#if track.explicit}
              <span
                class="text-caption-2 text-muted-foreground border-border shrink-0 rounded-[3px] border px-1 leading-4"
                aria-label="Explicit">E</span
              >
            {/if}
          </span>
          {#if artist || status || catalogAdds.isAdding(track.deezerId)}
            <span
              class="text-subheadline text-muted-foreground flex min-w-0 items-center gap-1.5 md:text-xs"
            >
              {#if artist}<span class="truncate">{artist}</span>{/if}
              {#if catalogAdds.isAdding(track.deezerId)}
                <span class="flex shrink-0 items-center gap-1" role="status">
                  <Spinner class="size-3.5" /> Adding
                </span>
              {:else if status}
                <span class="flex shrink-0 items-center gap-1">
                  <CircleCheck class="text-primary size-3.5" aria-hidden="true" />
                  {status}
                </span>
              {/if}
            </span>
          {/if}
          {#if isLoaded}<span class="sr-only">. Opens Now Playing</span>{/if}
        </span>
        <span class="text-muted-foreground hidden text-xs tabular-nums md:inline">
          {formatDuration(track.durationMs / 1000)}
        </span>
      </button>
      {#if song}
        <TrackRowMenu
          bind:this={() => menus[track.deezerId], (m) => (menus[track.deezerId] = m)}
          {song}
          onplay={() => onplay(index)}
        />
      {:else}
        <CatalogTrackMenu
          bind:this={() => menus[track.deezerId], (m) => (menus[track.deezerId] = m)}
          {track}
          {entry}
          onplay={() => onplay(index)}
        />
      {/if}
    </li>
  {/each}
</ol>

<style>
  .mh-eq {
    display: inline-flex;
    align-items: flex-end;
    justify-content: center;
    gap: 2px;
    height: 13px;
  }
  .mh-eq > i {
    width: 2.5px;
    height: 35%;
    border-radius: 1px;
    background: currentColor;
  }
  .mh-eq.is-playing > i {
    height: 100%;
    transform-origin: bottom;
    animation: mh-eq 0.9s ease-in-out infinite;
  }
  .mh-eq > i:nth-child(1) {
    animation-delay: -0.5s;
  }
  .mh-eq > i:nth-child(2) {
    animation-delay: -0.2s;
  }
  .mh-eq > i:nth-child(3) {
    animation-delay: -0.7s;
  }
  @keyframes mh-eq {
    0%,
    100% {
      transform: scaleY(0.3);
    }
    50% {
      transform: scaleY(1);
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .mh-eq.is-playing > i {
      height: 35%;
      animation: none;
    }
  }
</style>
