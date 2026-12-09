<script lang="ts">
  import { HardDrive, Heart, Music2 } from '@lucide/svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import type { LibraryEntry } from '#lib/library-feed.ts';
  import { cn } from '#lib/utils.ts';

  // The artwork of one Your Library entry, square except for an artist (a circle, as Spotify and
  // Apple Music both draw them). The two virtual collections get art of their own: Liked Songs the
  // tint's green with a heart, Local Files a dark server tile, so neither reads as an album.
  type Props = { entry: LibraryEntry; size?: number; class?: string };
  const { entry, size = 56, class: className }: Props = $props();

  const corner = $derived(size >= 120 ? 8 : 6);
  const glyph = $derived(Math.round(size * 0.42));
</script>

{#if entry.type === 'pinned' || entry.item.kind === 'collection'}
  {@const id = entry.type === 'pinned' ? entry.pinned.id : 'spotify-liked'}
  <span
    data-mh-library-art={id}
    aria-hidden="true"
    style:width="{size}px"
    style:height="{size}px"
    style:border-radius="{corner}px"
    class={cn(
      'grid shrink-0 place-items-center overflow-hidden text-white',
      id === 'liked' && 'bg-[linear-gradient(135deg,#0f7a3a_0%,#2fbd55_55%,#9be7a9_100%)]',
      id === 'local' &&
        'bg-[linear-gradient(135deg,#2c2c2e_0%,#1c1c1e_60%,#0b3d24_100%)] ring-1 ring-white/10 ring-inset',
      id === 'spotify-liked' && 'bg-[linear-gradient(135deg,#14532d_0%,#1db954_100%)]',
      className
    )}
  >
    {#if id === 'liked'}
      <Heart style="width:{glyph}px;height:{glyph}px" fill="currentColor" strokeWidth={0} />
    {:else if id === 'local'}
      <HardDrive
        style="width:{glyph}px;height:{glyph}px"
        class="text-[#2fbd55]"
        strokeWidth={1.75}
      />
    {:else}
      <Music2 style="width:{glyph}px;height:{glyph}px" strokeWidth={2} />
    {/if}
  </span>
{:else if entry.item.kind === 'playlist'}
  <PlaylistCover playlist={entry.item.playlist} {size} {corner} class={cn('shrink-0', className)} />
{:else if entry.item.kind === 'album'}
  <Cover
    artist={entry.item.album.artist}
    title={entry.item.album.title}
    coverUrl={entry.item.album.coverUrl}
    {size}
    {corner}
    caption={false}
    class={cn('shrink-0', className)}
  />
{:else}
  <Cover
    artist={entry.item.artist.coverArtist}
    title={entry.item.artist.coverTitle}
    coverUrl={entry.item.artist.coverUrl}
    {size}
    caption={false}
    class={cn('shrink-0 !rounded-full', className)}
  />
{/if}
