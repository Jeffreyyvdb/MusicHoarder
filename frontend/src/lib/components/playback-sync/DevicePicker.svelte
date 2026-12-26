<script lang="ts">
  import { Airplay, Cast, Check, Loader2, Unlink } from '@lucide/svelte';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import type { Snippet } from 'svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { playbackSync, type DeviceEntry } from '#lib/stores/playback-sync.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { DEVICE_ICONS } from './device-icons';

  /**
   * Unified playback output picker ("Play on"): groups MusicHoarder devices ("This device" +
   * active Connect sessions) and "Cast & speakers" (Google Cast receivers and AirPlay where
   * supported), plus a "Stop casting" action when casting is active.
   *
   * Renders a grouped bottom sheet on a phone and a popover menu on md+.
   */
  type Props = {
    trigger: Snippet<[Record<string, unknown>]>;
    /** Opened from inside Now Playing: above its z-60, in its dark media appearance. */
    nested?: boolean;
    align?: 'start' | 'center' | 'end';
  };
  const { trigger, nested = false, align = 'center' }: Props = $props();

  const isMobile = new IsMobile();
  let open = $state(false);

  const entries = $derived(playbackSync.entries);
  const castConnected = $derived(playerStore.castConnected);
  const castConnecting = $derived(playerStore.castConnecting);
  const castDeviceName = $derived(playerStore.castDeviceName);
  const castAvailable = $derived(playerStore.castAvailable);
  const castReceivers = $derived(playerStore.castReceivers);
  const airPlayAvailable = $derived(playerStore.airPlayAvailable);
  const showCastSection = $derived(
    castConnected || castConnecting || castAvailable || airPlayAvailable
  );
  const lonely = $derived(!playbackSync.hasOtherDevices && !showCastSection);
  const FOOTNOTE = 'Other devices appear here while MusicHoarder is open on them.';

  function choose(entry: DeviceEntry) {
    if (entry.status === 'transferring') return;
    open = false;
    if (entry.isThis && castConnected) {
      playerStore.stopCasting();
      return;
    }
    playbackSync.choose(entry);
  }

  function chooseCast() {
    open = false;
    void playerStore.startCasting();
  }

  function chooseAirPlay() {
    open = false;
    playerStore.showAirPlayPicker();
  }

  function stopCast() {
    open = false;
    playerStore.stopCasting();
  }

  function isEntryCurrent(entry: DeviceEntry): boolean {
    if (entry.isThis && castConnected) return false;
    return entry.current;
  }

  function statusLabel(entry: DeviceEntry): string | null {
    if (entry.isThis) return entry.detail;
    if (entry.status === 'transferring') return 'Switching…';
    if (entry.status === 'playing') return 'Playing';
    if (entry.status === 'paused') return 'Paused';
    return null;
  }
</script>

{#if isMobile.current}
  {@render trigger({
    onclick: () => (open = true),
    'aria-haspopup': 'dialog',
    'aria-expanded': open
  })}
  <!-- `dark` inside Now Playing: its sheets keep the media appearance whatever the app theme. -->
  <BottomSheet.Root
    bind:open
    title="Play on"
    {nested}
    class={nested ? mediaAppearance() : undefined}
  >
    {#snippet trailing()}
      <BottomSheet.Action prominent onclick={() => (open = false)}>Done</BottomSheet.Action>
    {/snippet}
    <GroupedList.Section header="MusicHoarder devices" footer={lonely ? FOOTNOTE : undefined}>
      {#each entries as entry (entry.deviceId)}
        {@const Icon = DEVICE_ICONS[entry.kind]}
        {@const status = statusLabel(entry)}
        {@const switching = entry.status === 'transferring'}
        {@const active = isEntryCurrent(entry)}
        <GroupedList.Row
          onclick={() => choose(entry)}
          label={entry.label}
          busy={switching}
          aria-current={active ? 'true' : undefined}
        >
          {#snippet leading()}
            <span
              aria-hidden="true"
              class="bg-muted text-foreground flex size-[29px] items-center justify-center rounded-[7px]"
            >
              <Icon class="size-[18px]" />
            </span>
          {/snippet}
          {#if status}
            <span
              class={cn(
                'text-subheadline truncate',
                (entry.status === 'playing' || switching) && !entry.isThis
                  ? 'text-primary'
                  : 'text-muted-foreground'
              )}
            >
              {status}
            </span>
          {/if}
          {#snippet trailing()}
            {#if switching}
              <Loader2
                class="text-primary size-5 animate-spin motion-reduce:animate-none"
                aria-hidden="true"
              />
            {:else if active}
              <Check class="text-primary size-5" strokeWidth={2.5} />
            {/if}
          {/snippet}
        </GroupedList.Row>
      {/each}
    </GroupedList.Section>

    {#if showCastSection}
      <GroupedList.Section header="Cast & speakers">
        {#if castConnected || castConnecting}
          <GroupedList.Row
            onclick={chooseCast}
            label={castDeviceName ?? 'Chromecast'}
            busy={castConnecting}
            aria-current={castConnected ? 'true' : undefined}
          >
            {#snippet leading()}
              <span
                aria-hidden="true"
                class="bg-primary/15 text-primary flex size-[29px] items-center justify-center rounded-[7px]"
              >
                <Cast class="size-[18px]" />
              </span>
            {/snippet}
            <span class="text-subheadline text-primary truncate">
              {castConnecting ? 'Connecting…' : 'Casting'}
            </span>
            {#snippet trailing()}
              {#if castConnecting}
                <Loader2
                  class="text-primary size-5 animate-spin motion-reduce:animate-none"
                  aria-hidden="true"
                />
              {:else}
                <Check class="text-primary size-5" strokeWidth={2.5} />
              {/if}
            {/snippet}
          </GroupedList.Row>
        {/if}

        {#each castReceivers.filter((r) => !r.connected) as receiver (receiver.id)}
          <GroupedList.Row onclick={chooseCast} label={receiver.name}>
            {#snippet leading()}
              <span
                aria-hidden="true"
                class="bg-muted text-foreground flex size-[29px] items-center justify-center rounded-[7px]"
              >
                <Cast class="size-[18px]" />
              </span>
            {/snippet}
            <span class="text-subheadline text-muted-foreground truncate">{receiver.subtitle}</span>
          </GroupedList.Row>
        {/each}

        {#if castAvailable && !castConnected && !castConnecting}
          <GroupedList.Row onclick={chooseCast} label="Google Cast">
            {#snippet leading()}
              <span
                aria-hidden="true"
                class="bg-muted text-foreground flex size-[29px] items-center justify-center rounded-[7px]"
              >
                <Cast class="size-[18px]" />
              </span>
            {/snippet}
            <span class="text-subheadline text-muted-foreground truncate">Chromecast</span>
          </GroupedList.Row>
        {/if}

        {#if airPlayAvailable}
          <GroupedList.Row onclick={chooseAirPlay} label="AirPlay">
            {#snippet leading()}
              <span
                aria-hidden="true"
                class="bg-muted text-foreground flex size-[29px] items-center justify-center rounded-[7px]"
              >
                <Airplay class="size-[18px]" />
              </span>
            {/snippet}
            <span class="text-subheadline text-muted-foreground truncate">AirPlay</span>
          </GroupedList.Row>
        {/if}
      </GroupedList.Section>
    {/if}

    {#if castConnected}
      <GroupedList.Section>
        <GroupedList.Row onclick={stopCast} label="Stop casting">
          {#snippet leading()}
            <span
              aria-hidden="true"
              class="bg-muted text-muted-foreground flex size-[29px] items-center justify-center rounded-[7px]"
            >
              <Unlink class="size-[18px]" />
            </span>
          {/snippet}
        </GroupedList.Row>
      </GroupedList.Section>
    {/if}
  </BottomSheet.Root>
{:else}
  <DropdownMenu.Root bind:open>
    <DropdownMenu.Trigger>
      {#snippet child({ props })}
        {@render trigger(props)}
      {/snippet}
    </DropdownMenu.Trigger>
    <!-- Inside Now Playing the menu takes its dark media appearance and opens above its z-60. -->
    <DropdownMenu.Content
      side="top"
      {align}
      sideOffset={8}
      class={cn('w-72', nested && 'z-[70]', nested && mediaAppearance())}
    >
      <DropdownMenu.Label>Play on</DropdownMenu.Label>
      <DropdownMenu.Separator />
      <DropdownMenu.Group>
        <DropdownMenu.Label class="text-muted-foreground pt-1.5 pb-1 text-xs font-medium">
          MusicHoarder devices
        </DropdownMenu.Label>
        {#each entries as entry (entry.deviceId)}
          {@const Icon = DEVICE_ICONS[entry.kind]}
          {@const status = statusLabel(entry)}
          {@const switching = entry.status === 'transferring'}
          {@const active = isEntryCurrent(entry)}
          <DropdownMenu.Item
            onSelect={(event) => {
              if (switching) {
                event.preventDefault();
                return;
              }
              choose(entry);
            }}
            aria-busy={switching ? 'true' : undefined}
            aria-disabled={switching ? 'true' : undefined}
            aria-current={active ? 'true' : undefined}
            class={cn('min-h-8 gap-2.5 py-1.5', switching && 'cursor-default')}
          >
            <span aria-hidden="true" class="flex size-4 shrink-0 items-center justify-center">
              {#if switching}
                <Loader2 class="text-primary size-4 animate-spin motion-reduce:animate-none" />
              {:else if active}
                <Check class="text-primary size-4" strokeWidth={2.5} />
              {/if}
            </span>
            <span class="flex min-w-0 flex-1 flex-col">
              <span class="truncate">{entry.label}</span>
              {#if status}
                <span
                  class={cn(
                    'truncate text-xs',
                    (entry.status === 'playing' || switching) && !entry.isThis
                      ? 'text-primary'
                      : 'text-muted-foreground'
                  )}
                >
                  {status}
                </span>
              {/if}
            </span>
            <Icon class="text-muted-foreground size-4" />
          </DropdownMenu.Item>
        {/each}
      </DropdownMenu.Group>

      {#if showCastSection}
        <DropdownMenu.Separator />
        <DropdownMenu.Group>
          <DropdownMenu.Label class="text-muted-foreground pt-1.5 pb-1 text-xs font-medium">
            Cast & speakers
          </DropdownMenu.Label>
          {#if castConnected || castConnecting}
            <DropdownMenu.Item
              onSelect={chooseCast}
              aria-busy={castConnecting ? 'true' : undefined}
              aria-current={castConnected ? 'true' : undefined}
              class="bg-accent min-h-8 gap-2.5 py-1.5"
            >
              <span aria-hidden="true" class="flex size-4 shrink-0 items-center justify-center">
                {#if castConnecting}
                  <Loader2 class="text-primary size-4 animate-spin motion-reduce:animate-none" />
                {:else}
                  <Check class="text-primary size-4" strokeWidth={2.5} />
                {/if}
              </span>
              <span class="flex min-w-0 flex-1 flex-col">
                <span class="truncate font-medium">{castDeviceName ?? 'Chromecast'}</span>
                <span class="text-primary truncate text-xs">
                  {castConnecting ? 'Connecting…' : 'Casting'}
                </span>
              </span>
              <Cast class="text-primary size-4" />
            </DropdownMenu.Item>
          {/if}

          {#each castReceivers.filter((r) => !r.connected) as receiver (receiver.id)}
            <DropdownMenu.Item onSelect={chooseCast} class="min-h-8 gap-2.5 py-1.5">
              <span aria-hidden="true" class="size-4 shrink-0"></span>
              <span class="flex min-w-0 flex-1 flex-col">
                <span class="truncate">{receiver.name}</span>
                <span class="text-muted-foreground truncate text-xs">{receiver.subtitle}</span>
              </span>
              <Cast class="text-muted-foreground size-4" />
            </DropdownMenu.Item>
          {/each}

          {#if castAvailable && !castConnected && !castConnecting}
            <DropdownMenu.Item onSelect={chooseCast} class="min-h-8 gap-2.5 py-1.5">
              <span aria-hidden="true" class="size-4 shrink-0"></span>
              <span class="flex min-w-0 flex-1 flex-col">
                <span class="truncate">Google Cast</span>
                <span class="text-muted-foreground truncate text-xs">Chromecast</span>
              </span>
              <Cast class="text-muted-foreground size-4" />
            </DropdownMenu.Item>
          {/if}

          {#if airPlayAvailable}
            <DropdownMenu.Item onSelect={chooseAirPlay} class="min-h-8 gap-2.5 py-1.5">
              <span aria-hidden="true" class="size-4 shrink-0"></span>
              <span class="flex min-w-0 flex-1 flex-col">
                <span class="truncate">AirPlay</span>
                <span class="text-muted-foreground truncate text-xs">AirPlay</span>
              </span>
              <Airplay class="text-muted-foreground size-4" />
            </DropdownMenu.Item>
          {/if}
        </DropdownMenu.Group>
      {/if}

      {#if castConnected}
        <DropdownMenu.Separator />
        <DropdownMenu.Item onSelect={stopCast} class="text-muted-foreground min-h-8 gap-2.5 py-1.5">
          <span class="flex-1 truncate">Stop casting</span>
          <Unlink class="size-4" />
        </DropdownMenu.Item>
      {/if}

      {#if lonely}
        <p class="text-muted-foreground px-1.5 pt-1 pb-1.5 text-xs pointer-coarse:px-3">
          {FOOTNOTE}
        </p>
      {/if}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/if}
