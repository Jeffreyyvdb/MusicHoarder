<script lang="ts">
  import { Gauge } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { formatSpeedLabel, PLAYBACK_SPEED_OPTIONS } from './playback-speed.ts';
</script>

<!-- This device's speed, which is not what anyone hears while another device plays. -->
{#if playerStore.speedAdjustable}
  <DropdownMenu.Sub>
    <DropdownMenu.SubTrigger>
      <Gauge />
      Playback speed
    </DropdownMenu.SubTrigger>
    <DropdownMenu.SubContent class="min-w-44">
      <DropdownMenu.RadioGroup
        value={String(playerStore.playbackRate)}
        onValueChange={(v) => playerStore.setPlaybackRate(Number(v))}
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
