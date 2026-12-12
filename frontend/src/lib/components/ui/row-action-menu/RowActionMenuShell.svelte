<script lang="ts" module>
  import type { Component } from 'svelte';
  import { buttonVariants } from '#lib/components/ui/button/index.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { cn } from '#lib/utils.ts';

  export type RowAction = {
    label: string;
    icon: Component;
    run: () => void;
    destructive?: boolean;
  };

  /** The ⋯ trigger's classes, worked out once: what `Button variant="ghost" size="icon"` renders. */
  const RESTING_TRIGGER = cn(
    buttonVariants({ variant: 'ghost', size: 'icon' }),
    'text-muted-foreground hover:text-foreground aria-expanded:text-foreground shrink-0 rounded-full pointer-coarse:size-11'
  );

  // Compact (below md) presents the actions as a bottom sheet, md+ as a menu at the ⋯ button. One
  // query for every row, made on first use: a list renders hundreds of these menus.
  let compactQuery: IsMobile | undefined;
  function isCompact(): boolean {
    compactQuery ??= new IsMobile();
    return compactQuery.current;
  }
</script>

<script lang="ts">
  import { Ellipsis } from '@lucide/svelte';
  import type { ClassValue } from 'svelte/elements';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';

  type Props = {
    /** Action groups to render once mounted. Read lazily so idle rows skip building them. */
    groups: RowAction[][];
    /** Accessible label for the ⋯ trigger button. */
    triggerLabel: string;
    /** Extra classes for the ⋯ trigger button (e.g. hover-reveal on desktop rows). */
    triggerClass?: ClassValue;
    /** Extra attributes forwarded to the ⋯ trigger (e.g. `data-queue-menu`, `data-drag-ignore`). */
    triggerProps?: Record<string, unknown>;
    /** Classes for desktop `DropdownMenu.Content`. */
    contentClass?: ClassValue;
    /** Title shown in the mobile `BottomSheet` header. */
    sheetTitle: string;
    /** Optional subtitle shown in the mobile `BottomSheet` header. */
    sheetDescription?: string;
    /** Extra classes for the mobile `BottomSheet`. */
    sheetClass?: ClassValue;
    /** Lifts the mobile `BottomSheet` above Now Playing (z-70). */
    nested?: boolean;
    /** Called whenever open state transitions. */
    onOpenChange?: (open: boolean) => void;
    /** Forwarded to `DropdownMenu.Content` and `BottomSheet.Root` for custom focus return. */
    onCloseAutoFocus?: (e: Event) => void;
  };

  const {
    groups,
    triggerLabel,
    triggerClass,
    triggerProps,
    contentClass = 'max-h-(--bits-dropdown-menu-content-available-height) w-60 pointer-coarse:w-72',
    sheetTitle,
    sheetDescription,
    sheetClass,
    nested = false,
    onOpenChange,
    onCloseAutoFocus
  }: Props = $props();

  let open = $state(false);
  // A list builds one of these per row, and the menu machinery (the popper, its anchor, the focus
  // and dismiss layers) was close to half of what a row cost to create, paid again for every row
  // a scroll or a search brings in. Until it is first opened the menu is only its ⋯ button.
  let mounted = $state(false);
  // Set while the menu is open from a touch-and-hold or a right-click: the content then anchors at
  // that point instead of at the ⋯ button, the way an iOS context menu grows from the finger.
  let anchor = $state<LongPressPoint | null>(null);
  const customAnchor = $derived.by(() => {
    const point = anchor;
    if (!point) return null;
    return { getBoundingClientRect: () => new DOMRect(point.x, point.y, 0, 0) };
  });

  // Outlives `anchor`, which the close clears: the menu's glass plays its close as it opened.
  let openedAtPoint = $state(false);

  function setOpen(next: boolean) {
    if (next) {
      mounted = true;
      openedAtPoint = anchor !== null;
    }
    open = next;
    if (!next) anchor = null;
    onOpenChange?.(next);
  }

  /** Open the menu at a point — the row's long-press and right-click. */
  export function openAt(point: LongPressPoint) {
    anchor = point;
    setOpen(true);
  }

  // The sheet closes before its action runs, as an iOS action sheet does, so the sheet or page
  // the action opens is the only thing on screen.
  function pick(action: RowAction) {
    setOpen(false);
    action.run();
  }
</script>

{#if !mounted || isCompact()}
  <!-- A plain element with the trigger's look: the Button component and an icon component per row
       were, after the menu itself, most of what was left of a row's cost. On a phone it stays the
       trigger, for the sheet below. -->
  <button
    type="button"
    data-slot="button"
    {...triggerProps}
    aria-label={triggerLabel}
    aria-haspopup={isCompact() ? 'dialog' : 'menu'}
    aria-expanded={open}
    class={cn(RESTING_TRIGGER, triggerClass)}
    onclick={(e) => {
      // The row behind this button plays or opens the song on click; the menu must not.
      e.stopPropagation();
      setOpen(true);
    }}
    onkeydown={(e) => {
      // Rows handle Enter/Space themselves; keep the button's own key press from reaching them.
      e.stopPropagation();
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        setOpen(true);
      }
    }}
  >
    <!-- lucide's ellipsis, inline -->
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
          {...triggerProps}
          variant="ghost"
          size="icon"
          aria-label={triggerLabel}
          class={cn(
            'text-muted-foreground hover:text-foreground aria-expanded:text-foreground shrink-0 rounded-full pointer-coarse:size-11',
            triggerClass
          )}
          onclick={(e: MouseEvent) => {
            // The row behind this button plays or opens the song on click; the menu must not.
            e.stopPropagation();
            (props.onclick as ((ev: MouseEvent) => void) | undefined)?.(e);
          }}
          onkeydown={(e: KeyboardEvent) => {
            // Rows handle Enter/Space themselves; keep the trigger's own key press from reaching them.
            e.stopPropagation();
            (props.onkeydown as ((ev: KeyboardEvent) => void) | undefined)?.(e);
          }}
        >
          <Ellipsis class="size-5" />
        </Button>
      {/snippet}
    </DropdownMenu.Trigger>
    <!-- Capped at the room the screen has: opened from a row mid-way down a phone, the full menu is
       taller than the space on either side, and it would run off the top, Play and all. -->
    <DropdownMenu.Content
      {customAnchor}
      detached={openedAtPoint}
      side="bottom"
      align={anchor ? 'start' : 'end'}
      {onCloseAutoFocus}
      class={contentClass}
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
  <!-- showClose off: Cancel is the way out, at the bottom where the thumb is (see ActionSheet). -->
  <BottomSheet.Root
    bind:open={() => open, setOpen}
    {nested}
    showClose={false}
    class={sheetClass}
    title={sheetTitle}
    description={sheetDescription}
    {onCloseAutoFocus}
  >
    <div class={cn('flex flex-col', nested ? 'gap-3' : 'gap-4')}>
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
