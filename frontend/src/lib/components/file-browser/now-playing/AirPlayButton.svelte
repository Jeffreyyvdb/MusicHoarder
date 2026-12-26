<script lang="ts">
  import { Airplay, Cast } from '@lucide/svelte';
  import { nativePlatform } from '#lib/native/shell.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';

  type Props = {
    /** Only show when this track is the one loaded in the player. */
    visible?: boolean;
  };
  const { visible = true }: Props = $props();

  const isAndroidCast = $derived(
    nativePlatform() === 'android' && playerStore.castAvailable && !playerStore.airPlayAvailable
  );
</script>

{#if playerStore.airPlayAvailable && visible}
  <button
    type="button"
    class="text-muted-foreground focus-visible:ring-ring flex size-11 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
    aria-label="AirPlay"
    title="AirPlay"
    onclick={() => playerStore.showAirPlayPicker()}
  >
    <Airplay class="size-[22px]" />
  </button>
{:else if isAndroidCast && visible}
  <button
    type="button"
    class="text-muted-foreground focus-visible:ring-ring flex size-11 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
    aria-label="Cast"
    title="Cast"
    onclick={() => void playerStore.startCasting()}
  >
    <Cast class="size-[22px]" />
  </button>
{/if}
