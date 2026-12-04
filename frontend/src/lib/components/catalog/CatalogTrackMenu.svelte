<script lang="ts">
  import { Ellipsis, ListEnd, ListStart, Play, Plus } from '@lucide/svelte';
  import type { Component } from 'svelte';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import type { CatalogTrack } from '#lib/api-client.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { queuePlayerSong } from '#lib/queue/queue-actions.ts';
  import type { PlayerSong } from '#lib/stores/player.svelte.ts';

  type Props = {
    track: CatalogTrack;
    entry: PlayerSong;
    /** Plays the list this row belongs to, starting at it. */
    onplay: () => void;
  };
  const { track, entry, onplay }: Props = $props();

  const isMobile = new IsMobile();

  let open = $state(false);
  let openedOnce = $state(false);
  let anchor = $state<LongPressPoint | null>(null);
  const customAnchor = $derived.by(() => {
    const point = anchor;
    if (!point) return null;
    return { getBoundingClientRect: () => new DOMRect(point.x, point.y, 0, 0) };
  });

  function setOpen(next: boolean) {
    if (next) openedOnce = true;
    open = next;
    if (!next) anchor = null;
  }

  export function openAt(point: LongPressPoint) {
    anchor = point;
    setOpen(true);
  }

  type RowAction = { label: string; icon: Component; run: () => void };

  const groups = $derived.by((): RowAction[][] => {
    const playback: RowAction[] = [
      { label: 'Play', icon: Play, run: onplay },
      { label: 'Play next', icon: ListStart, run: () => queuePlayerSong(entry, 'next') },
      { label: 'Add to queue', icon: ListEnd, run: () => queuePlayerSong(entry, 'last') }
    ];
    const library: RowAction[] = catalogAdds.canAdd(track)
      ? [{ label: 'Add to library', icon: Plus, run: () => void catalogAdds.add(track) }]
      : [];
    return [playback, library].filter((group) => group.length > 0);
  });

  function pick(action: RowAction) {
    setOpen(false);
    action.run();
  }

  const triggerClass =
    'text-muted-foreground hover:text-foreground aria-expanded:text-foreground shrink-0 rounded-full pointer-coarse:size-11';
</script>

{#if !openedOnce || isMobile.current}
  <Button
    variant="ghost"
    size="icon"
    aria-label="More for {track.title}"
    aria-haspopup={isMobile.current ? 'dialog' : 'menu'}
    aria-expanded={open}
    class={triggerClass}
    onclick={() => setOpen(true)}
  >
    <Ellipsis class="size-5" />
  </Button>
{:else}
  <DropdownMenu.Root bind:open={() => open, setOpen}>
    <DropdownMenu.Trigger>
      {#snippet child({ props })}
        <Button
          {...props}
          variant="ghost"
          size="icon"
          aria-label="More for {track.title}"
          class={triggerClass}
        >
          <Ellipsis class="size-5" />
        </Button>
      {/snippet}
    </DropdownMenu.Trigger>
    <DropdownMenu.Content
      {customAnchor}
      side="bottom"
      align={anchor ? 'start' : 'end'}
      class="max-h-(--bits-dropdown-menu-content-available-height) w-60 pointer-coarse:w-72"
    >
      {#each groups as group, i (i)}
        {#if i > 0}<DropdownMenu.Separator />{/if}
        <DropdownMenu.Group>
          {#each group as action (action.label)}
            <DropdownMenu.Item onSelect={action.run}>
              <action.icon />
              {action.label}
            </DropdownMenu.Item>
          {/each}
        </DropdownMenu.Group>
      {/each}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/if}

{#if openedOnce && isMobile.current}
  <BottomSheet.Root
    bind:open={() => open, setOpen}
    title={track.title}
    description={[track.artist, track.album].filter(Boolean).join(' · ')}
    showClose={false}
  >
    <div class="flex flex-col gap-4">
      {#each groups as group, i (i)}
        <GroupedList.Section>
          {#each group as action (action.label)}
            <GroupedList.Row label={action.label} onclick={() => pick(action)}>
              {#snippet trailing()}
                <action.icon aria-hidden="true" class="text-muted-foreground size-5" />
              {/snippet}
            </GroupedList.Row>
          {/each}
        </GroupedList.Section>
      {/each}
      <GroupedList.Section>
        <GroupedList.Row onclick={() => setOpen(false)}>
          <span class="text-body text-primary text-center font-semibold">Cancel</span>
        </GroupedList.Row>
      </GroupedList.Section>
    </div>
  </BottomSheet.Root>
{/if}
