<script lang="ts">
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import PlaybackEqualizer from '#lib/components/PlaybackEqualizer.svelte';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';

  type Props = {
    artist: string;
    title: string;
    coverUrl?: string | null;
    fallbackUrl?: string | null;
    eager?: boolean;
    coverClass?: string;
    loaded?: boolean;
    playing?: boolean;
    loading?: boolean;
  };

  const {
    artist,
    title,
    coverUrl = null,
    fallbackUrl = null,
    eager = false,
    coverClass,
    loaded = false,
    playing = false,
    loading = false
  }: Props = $props();
</script>

<span class="relative shrink-0">
  <Cover
    {artist}
    {title}
    {coverUrl}
    {fallbackUrl}
    size={48}
    corner={6}
    dprCap={3}
    {eager}
    class={coverClass}
  />
  {#if loading || loaded}
    <span
      class="absolute inset-0 grid place-items-center rounded-[6px] bg-black/45 text-white"
      aria-hidden="true"
    >
      {#if loading}
        <Spinner class="size-4" />
      {:else}
        <PlaybackEqualizer {playing} />
      {/if}
    </span>
  {/if}
</span>
