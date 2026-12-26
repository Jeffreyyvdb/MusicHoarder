<script lang="ts">
  import {
    CircleCheck,
    Disc3,
    ListMusic,
    ListPlus,
    MessageSquareQuote,
    MicVocal,
    Plus
  } from '@lucide/svelte';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import type { Snippet } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import { toast } from 'svelte-sonner';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import FavouriteButton from '#lib/components/ui/favourite-button/FavouriteButton.svelte';
  import LyricsPanel from '#lib/components/file-browser/LyricsPanel.svelte';
  import NowPlayingMoreMenuShell from '#lib/components/file-browser/now-playing/NowPlayingMoreMenuShell.svelte';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import SongTransport from '#lib/components/file-browser/SongTransport.svelte';
  import AirPlayButton from '#lib/components/file-browser/now-playing/AirPlayButton.svelte';
  import NowPlayingLayout from '#lib/components/file-browser/now-playing/NowPlayingLayout.svelte';
  import NowPlayingModeButton from '#lib/components/file-browser/now-playing/NowPlayingModeButton.svelte';
  import NowPlayingQueue from '#lib/components/file-browser/now-playing/NowPlayingQueue.svelte';
  import NowPlayingSourceLink from '#lib/components/file-browser/now-playing/NowPlayingSourceLink.svelte';
  import { buildQueuePreview } from '#lib/components/file-browser/now-playing/queue-preview.ts';
  import type { Stage } from '#lib/components/file-browser/now-playing/mode-motion.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { isCatalogLiked, libraryCopyOf, toggleCatalogLike } from '#lib/catalog-library.ts';
  import { createCatalogLyrics } from '#lib/lyrics/catalog-lyrics.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import type { DetailMode } from '#lib/stores/song-detail.svelte.ts';

  type Props = {
    song: PlayerSong & { catalogId: string };
    requestedMode?: DetailMode;
    /** Changes on every open(), so a repeat request still applies. */
    requestSeq?: number;
    onClose: () => void;
  };
  const { song, requestedMode, requestSeq = 0, onClose }: Props = $props();

  const wide = new MediaQuery('(min-width: 1024px)');

  const isLoaded = $derived(playerStore.currentSong?.id === song.id);
  const isPlaying = $derived(isLoaded && playerStore.isPlaying);
  const playbackSource = $derived(isLoaded ? playerStore.playbackSource : null);

  const queueAvailable = $derived(playerStore.queueEditable);
  let view = $state<'lyrics' | 'queue' | null>(null);
  let appliedSeq: number | null = null;
  $effect(() => {
    if (appliedSeq === requestSeq) return;
    appliedSeq = requestSeq;
    if (requestedMode)
      view = requestedMode === 'queue' || requestedMode === 'lyrics' ? requestedMode : null;
  });
  const stage = $derived<Stage>(view === 'queue' && !queueAvailable ? null : view);

  const lyrics = createCatalogLyrics(() => song.catalogId);
  $effect(() => lyrics.sync());
  const lyricsMissing = $derived(lyrics.instrumental ? 'instrumental' : 'none for this song');

  function pressLyrics() {
    if (view === 'lyrics') view = null;
    else if (lyrics.none)
      toast(lyrics.instrumental ? 'This song is instrumental' : 'No lyrics for this song');
    else view = 'lyrics';
  }

  const queuePreview = $derived.by(() => {
    const enabled = isLoaded && queueAvailable;
    const previewLimit = wide.current ? 5 : 3;
    return buildQueuePreview({
      enabled,
      wide: wide.current,
      upNext: enabled ? playerStore.upNextSlice(previewLimit) : [],
      repeatLoop: enabled ? playerStore.repeatLoopSlice(previewLimit) : [],
      onSelect: (index) => playerStore.skipToInQueue(index),
      onSelectRepeatLoop: (index) => playerStore.skipToRepeatLoop(index)
    });
  });

  $effect(() => catalogAdds.know(song.catalogId));
  const track = $derived(catalogAdds.track(song.catalogId));
  const canSave = $derived(canRequestMusic(page.data.user));
  const own = $derived(track ? libraryCopyOf(track) : undefined);
  const saved = $derived(own ? 'In library' : track && canSave ? catalogAdds.labelOf(track) : null);
  const isAdding = $derived(catalogAdds.isAdding(song.catalogId));
  const isLiked = $derived(track ? isCatalogLiked(track) : false);

  let playlistOpen = $state(false);

  function go(href: string) {
    onClose();
    void goto(href);
  }
</script>

{#snippet heart(size: 'lg' | 'md')}
  {#if canSave}
    <FavouriteButton
      liked={isLiked}
      disabled={!track}
      busy={isAdding}
      onclick={() => track && void toggleCatalogLike(track)}
      class="focus-visible:ring-ring relative z-10 size-11 shrink-0 rounded-full hover:bg-transparent focus-visible:ring-2 active:scale-90"
      iconClass={cn(
        size === 'lg' ? 'size-6' : 'size-5',
        isLiked ? 'text-[var(--np-liked,var(--primary))]' : 'text-foreground'
      )}
    />
  {/if}
{/snippet}

{#snippet condensedRight()}
  {@render heart('md')}
{/snippet}

{#snippet consoleLike()}
  {#if canSave}
    {@render heart('md')}
    <small aria-hidden="true">Like</small>
  {/if}
{/snippet}

{#snippet moreMenu()}
  {#if track && (canSave || track.albumId || track.artistId)}
    {@const { albumId, artistId } = track}
    <NowPlayingMoreMenuShell class="focus-visible:ring-ring relative z-10 focus-visible:ring-2">
      <DropdownMenu.Group>
        {#if canSave}
          {#if !own && catalogAdds.canAdd(track)}
            <DropdownMenu.Item onSelect={() => void catalogAdds.add(track)}>
              <Plus />
              Add to library
            </DropdownMenu.Item>
          {/if}
          <DropdownMenu.Item onSelect={() => (playlistOpen = true)}>
            <ListPlus />
            Add to playlist…
          </DropdownMenu.Item>
        {/if}
        {#if albumId}
          <DropdownMenu.Item onSelect={() => go(`/catalog/album/${albumId}`)}>
            <Disc3 />
            Go to album
          </DropdownMenu.Item>
        {/if}
        {#if artistId}
          <DropdownMenu.Item onSelect={() => go(`/catalog/artist/${artistId}`)}>
            <MicVocal />
            Go to artist
          </DropdownMenu.Item>
        {/if}
      </DropdownMenu.Group>
    </NowPlayingMoreMenuShell>
  {:else}
    <span class="w-11 shrink-0" aria-hidden="true"></span>
  {/if}
{/snippet}

{#snippet titleBlock(withHeart = true)}
  <div class="flex min-w-0 items-center gap-2">
    <div class="min-w-0 flex-1">
      <h2 class="text-title-2 truncate" title={song.title}>{song.title}</h2>
      <p class="text-body text-muted-foreground truncate">
        {song.artist}{song.album ? ` — ${song.album}` : ''}
      </p>
    </div>
    {#if withHeart}{@render heart('lg')}{/if}
  </div>
  <p class="text-footnote text-muted-foreground mt-1 flex items-center gap-1">
    {#if isAdding}
      <Spinner class="size-3.5" /> Adding…
    {:else if saved}
      <CircleCheck class="text-primary size-3.5" aria-hidden="true" /> {saved}
    {:else}
      Streaming from the catalog
    {/if}
  </p>
{/snippet}

{#snippet transport(layout?: Snippet<[Snippet, Snippet, Snippet]>)}
  <SongTransport
    isActive={isLoaded}
    {isPlaying}
    fallbackDuration={0}
    onPlayToggle={() => playerStore.togglePlay()}
    {layout}
    media
    shuffle
  />
{/snippet}

{#snippet bottomRow()}
  <div class="flex items-center justify-evenly" data-mh-rocker>
    <NowPlayingModeButton
      label="Lyrics"
      icon={MessageSquareQuote}
      active={stage === 'lyrics'}
      mediaToggle
      wide={wide.current}
      availability={lyrics.none ? 'none' : 'ready'}
      why={lyricsMissing}
      onclick={pressLyrics}
    />
    <AirPlayButton visible={isLoaded} />
    {#if queueAvailable}
      <NowPlayingModeButton
        label="Queue"
        icon={ListMusic}
        active={stage === 'queue'}
        wide={wide.current}
        onclick={() => (view = view === 'queue' ? null : 'queue')}
      />
    {/if}
  </div>
{/snippet}

{#snippet modeContent()}
  {#if stage === 'queue'}
    <NowPlayingQueue wide={wide.current} />
  {:else if stage === 'lyrics'}
    <!-- The mask fades lines out under the chrome at both edges, as for a library song. -->
    <div
      class={cn(
        'flex min-h-0 flex-1 flex-col [mask-image:linear-gradient(to_bottom,transparent,#000_24px,#000_calc(100%-40px),transparent)] pt-3',
        wide.current ? 'mx-auto w-full max-w-3xl' : 'px-6'
      )}
    >
      {#key song.id}
        <LyricsPanel
          variant="theater"
          songId={song.id}
          doc={lyrics.doc}
          isInstrumental={lyrics.instrumental}
          currentTimeMs={isLoaded ? playerStore.currentTime * 1000 : null}
          onSeek={isLoaded ? (timeMs) => playerStore.seek(timeMs / 1000) : undefined}
          readOnly
        />
      {/key}
    </div>
  {/if}
{/snippet}

{#snippet sourceLink()}
  <NowPlayingSourceLink source={playbackSource} onNavigate={onClose} />
{/snippet}

<NowPlayingLayout
  wide={wide.current}
  {stage}
  trackTitle={song.title}
  trackArtist={song.artist}
  albumTitle={song.album ?? song.title}
  coverUrl={song.coverUrl ?? null}
  isCurrentlyLoaded={isLoaded}
  isCurrentlyPlaying={isPlaying}
  artPlaying={isPlaying}
  showQueuePreview={isLoaded}
  {queuePreview}
  {onClose}
  onShowArtwork={() => (view = null)}
  headerCenter={sourceLink}
  headerRight={moreMenu}
  {condensedRight}
  {consoleLike}
  {titleBlock}
  {transport}
  {bottomRow}
  {modeContent}
/>

{#if track}
  <LazyOverlay
    active={playlistOpen}
    load={() => import('#lib/components/v2/AddToPlaylistSheet.svelte')}
    onError={() => (playlistOpen = false)}
  >
    {#snippet children(AddToPlaylistSheetView)}
      <AddToPlaylistSheetView
        bind:open={playlistOpen}
        nested
        catalogTrack={track}
        label={song.title}
      />
    {/snippet}
  </LazyOverlay>
{/if}
