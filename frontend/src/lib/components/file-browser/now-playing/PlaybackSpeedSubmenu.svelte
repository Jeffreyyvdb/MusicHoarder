<script lang="ts">
  import { Gauge } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { formatSpeedLabel, PLAYBACK_SPEED_OPTIONS } from './playback-speed.ts';

  const { playback }: { playback?: SharePlaybackBridge } = $props();
  const player = $derived(playback ?? playerStore);
</script>

<!-- This device's speed, which is not what anyone hears while another device plays. -->
{#if player.speedAdjustable}
  <DropdownMenu.Sub>
    <DropdownMenu.SubTrigger>
      <Gauge />
      Playback speed
    </DropdownMenu.SubTrigger>
    <DropdownMenu.SubContent class="min-w-44">
      <DropdownMenu.RadioGroup
        value={String(player.playbackRate)}
        onValueChange={(v) => player.setPlaybackRate(Number(v))}
      >
        {#each PLAYBACK_SPEED_OPTIONS as rate (rate)}
          <DropdownMenu.RadioItem value={String(rate)} class="tabular-nums">
            {formatSpeedLabel(rate)}
          </DropdownMenu.RadioItem>
        {/each}
      </DropdownMenu.RadioGroup>
    </DropdownMenu.SubContent>
  </DropdownMenu.Sub>
{/if}
