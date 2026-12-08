<script lang="ts" module>
  import { buttonVariants } from '#lib/components/ui/button/index.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { cn } from '#lib/utils.ts';

  /** Plain resting trigger classes matching `Button variant="ghost" size="icon"`. */
  const RESTING_TRIGGER = cn(
    buttonVariants({ variant: 'ghost', size: 'icon' }),
    'text-muted-foreground hover:text-foreground aria-expanded:text-foreground shrink-0 rounded-full pointer-coarse:size-11'
  );

  // One shared media query across all queue rows: below md opens a nested BottomSheet, md+ opens
  // a DropdownMenu above the Now Playing overlay.
  let compactQuery: IsMobile | undefined;
  function isCompact(): boolean {
    compactQuery ??= new IsMobile();
    return compactQuery.current;
  }
</script>

<script lang="ts">
  import { ChevronDown, ChevronsUp, ChevronUp, Ellipsis, Trash2 } from '@lucide/svelte';
  import type { Component } from 'svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { mediaAppearance, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import type { PlayerSong } from '#lib/stores/player.svelte.ts';
  import { queueRowMoveCapabilities, type QueueSectionBounds } from './queue-row-actions.ts';

  /**
   * Single-pointer actions for an editable queue row (WCAG 2.2 SC 2.5.7 / G219): Move up, Move
   * down, Move to top, and Remove from queue. Lazy-mounted on first open (like `TrackRowMenu`) so
   * queue scrolling never pays for idle menu portals.
   */
  type Props = {
    song: PlayerSong;
    pos: number;
    section: QueueSectionBounds;
    onmove: (to: number) => void;
    onremove: () => void;
  };
  const { song, pos, section, onmove, onremove }: Props = $props();

  const skinForced = useSkinOverride();

  let open = $state(false);
  let mounted = $state(false);
  let suppressAutoFocus = false;

  function setOpen(next: boolean) {
    if (next) mounted = true;
    open = next;
  }

  function runMove(to: number) {
    // Let NowPlayingQueue return focus to the moved row's menu trigger instead of bits-ui
    // restoring focus to the pre-move DOM position.
    suppressAutoFocus = true;
    onmove(to);
  }

  function handleCloseAutoFocus(e: Event) {
    if (!suppressAutoFocus) return;
    e.preventDefault();
    suppressAutoFocus = false;
  }

  type RowAction = {
    label: string;
    icon: Component;
    run: () => void;
    destructive?: boolean;
  };

  const groups = $derived.by((): RowAction[][] => {
    const caps = queueRowMoveCapabilities(pos, section);
    const reorder: RowAction[] = [];
    if (caps.canMoveUp) {
      reorder.push({ label: 'Move up', icon: ChevronUp, run: () => runMove(pos - 1) });
    }
    if (caps.canMoveDown) {
      reorder.push({ label: 'Move down', icon: ChevronDown, run: () => runMove(pos + 1) });
    }
    if (caps.canMoveToTop) {
      reorder.push({ label: 'Move to top', icon: ChevronsUp, run: () => runMove(section.start) });
    }
    const removal: RowAction[] = [
      { label: 'Remove from queue', icon: Trash2, run: onremove, destructive: true }
    ];
    return [reorder, removal].filter((group) => group.length > 0);
  });

  function pick(action: RowAction) {
    setOpen(false);
    action.run();
  }
</script>

{#if !mounted || isCompact()}
  <button
    type="button"
    data-slot="button"
    data-queue-menu={pos}
    data-drag-ignore
    aria-label="Actions for {song.title}"
    aria-haspopup={isCompact() ? 'dialog' : 'menu'}
    aria-expanded={open}
    class={RESTING_TRIGGER}
    onclick={(e) => {
      e.stopPropagation();
      setOpen(true);
    }}
    onkeydown={(e) => {
      e.stopPropagation();
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        setOpen(true);
      }
    }}
  >
    <svg
      class="size-5"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      stroke-width="2"
      stroke-linecap="round"
      stroke-linejoin="round"
      aria-hidden="true"
    >
      <circle cx="12" cy="12" r="1" /><circle cx="19" cy="12" r="1" /><circle
        cx="5"
        cy="12"
        r="1"
      />
    </svg>
  </button>
{:else}
  <DropdownMenu.Root bind:open={() => open, setOpen}>
    <DropdownMenu.Trigger>
      {#snippet child({ props })}
        <Button
          {...props}
          variant="ghost"
          size="icon"
          data-queue-menu={pos}
          data-drag-ignore
          aria-label="Actions for {song.title}"
          class="text-muted-foreground hover:text-foreground aria-expanded:text-foreground shrink-0 rounded-full pointer-coarse:size-11"
          onclick={(e: MouseEvent) => {
            e.stopPropagation();
            (props.onclick as ((ev: MouseEvent) => void) | undefined)?.(e);
          }}
          onkeydown={(e: KeyboardEvent) => {
            e.stopPropagation();
            (props.onkeydown as ((ev: KeyboardEvent) => void) | undefined)?.(e);
          }}
        >
          <Ellipsis class="size-5" />
        </Button>
      {/snippet}
    </DropdownMenu.Trigger>
    <!-- z-[70]: above Now Playing's z-60 overlay; mediaAppearance() keeps it dark unless skinned. -->
    <DropdownMenu.Content
      side="bottom"
      align="end"
      onCloseAutoFocus={handleCloseAutoFocus}
      class={['z-[70] w-52', mediaAppearance(skinForced())]}
    >
      {#each groups as group, i (i)}
        {#if i > 0}<DropdownMenu.Separator />{/if}
        <DropdownMenu.Group>
          {#each group as action (action.label)}
            <DropdownMenu.Item
              variant={action.destructive ? 'destructive' : 'default'}
              onSelect={action.run}
            >
              <action.icon />
              {action.label}
            </DropdownMenu.Item>
          {/each}
        </DropdownMenu.Group>
      {/each}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/if}

{#if mounted && isCompact()}
  <BottomSheet.Root
    bind:open={() => open, setOpen}
    nested
    showClose={false}
    class={mediaAppearance(skinForced())}
    title={song.title}
    description={song.artist}
    onCloseAutoFocus={handleCloseAutoFocus}
  >
    <div class="flex flex-col gap-3">
      {#each groups as group, i (i)}
        <GroupedList.Section>
          {#each group as action (action.label)}
            <GroupedList.Row
              label={action.label}
              destructive={action.destructive}
              onclick={() => pick(action)}
            >
              {#snippet trailing()}
                <action.icon
                  aria-hidden="true"
                  class={cn(
                    'size-5',
                    action.destructive ? 'text-destructive-text' : 'text-muted-foreground'
                  )}
                />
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
