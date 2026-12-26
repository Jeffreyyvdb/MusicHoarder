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
    disabled?: boolean;
    busy?: boolean;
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
  import type { Snippet } from 'svelte';
  import type { ClassValue } from 'svelte/elements';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import {
    focusElement,
    handleMenuTriggerKeyDown,
    isElementFocused,
    loadDropdownMenuModule,
    type MenuFocusTarget
  } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';
  import { loadRowActionSheet, prefetchViews } from '#lib/lazy-views.ts';

  type Props = {
    /** Action groups to render once mounted. Read lazily so idle rows skip building them. */
    groups: RowAction[][];
    /** Optional interactive header rendered above the first group (e.g. star rating picker). */
    header?: Snippet;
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
    /** Forwarded to `DropdownMenu.Content` and `BottomSheet.Root` for custom focus return. */
    onCloseAutoFocus?: (e: Event) => void;
  };

  const {
    groups,
    header,
    triggerLabel,
    triggerClass,
    triggerProps,
    contentClass = 'max-h-(--bits-dropdown-menu-content-available-height) w-60 pointer-coarse:w-72',
    sheetTitle,
    sheetDescription,
    sheetClass,
    nested = false,
    onCloseAutoFocus
  }: Props = $props();

  let open = $state(false);
  // A list builds one of these per row, and the menu machinery (the popper, its anchor, the focus
  // and dismiss layers) was close to half of what a row cost to create, paid again for every row
  // a scroll or a search brings in. Until it is first opened the menu is only its ⋯ button.
  let mounted = $state(false);
  let restingTriggerEl = $state<HTMLButtonElement | null>(null);
  let dropdownTriggerRef = $state<HTMLElement | null>(null);
  let pendingTriggerFocus = $state(false);
  let initialFocusTarget = $state<MenuFocusTarget | null>(null);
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
      if (!mounted && !isCompact() && isElementFocused(restingTriggerEl)) {
        pendingTriggerFocus = true;
      }
      mounted = true;
      openedAtPoint = anchor !== null;
    } else {
      anchor = null;
      initialFocusTarget = null;
      pendingTriggerFocus = false;
    }
    open = next;
  }

  function openFromRestingTrigger(target: MenuFocusTarget | null) {
    initialFocusTarget = target;
    setOpen(true);
  }

  $effect(() => {
    if (!pendingTriggerFocus || !dropdownTriggerRef) return;
    pendingTriggerFocus = false;
    if (!isElementFocused(dropdownTriggerRef)) {
      focusElement(dropdownTriggerRef);
    }
  });

  /** Open the menu at a point — the row's long-press and right-click. */
  export function openAt(point: LongPressPoint) {
    anchor = point;
    initialFocusTarget = null;
    setOpen(true);
  }

  /** Fetches whichever of the two this width opens. */
  function prefetch() {
    prefetchViews(isCompact() ? loadRowActionSheet : loadDropdownMenuModule);
  }
</script>

{#if !mounted || isCompact()}
  <!-- A plain element with the trigger's look: the Button component and an icon component per row
       were, after the menu itself, most of what was left of a row's cost. On a phone it stays the
       trigger, for the sheet below. -->
  <button
    bind:this={restingTriggerEl}
    type="button"
    data-slot="button"
    {...triggerProps}
    aria-label={triggerLabel}
    aria-haspopup={isCompact() ? 'dialog' : 'menu'}
    aria-expanded={open}
    class={cn(RESTING_TRIGGER, triggerClass)}
    onpointerenter={prefetch}
    onfocus={prefetch}
    onclick={(e) => {
      // The row behind this button plays or opens the song on click; the menu must not.
      e.stopPropagation();
      openFromRestingTrigger(e.detail === 0 ? 'first' : null);
    }}
    onkeydown={(e) => {
      // Rows handle Enter/Space themselves; keep the button's own key press from reaching them.
      e.stopPropagation();
      handleMenuTriggerKeyDown(e, {
        open,
        onOpen: (target) => openFromRestingTrigger(target),
        onCancel: () => setOpen(false)
      });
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
  <LazyDropdownMenu
    bind:open={() => open, setOpen}
    bind:triggerRef={dropdownTriggerRef}
    {initialFocusTarget}
  >
    {#snippet trigger({ props })}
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
    {#snippet content(DropdownMenu)}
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
        {#if header}
          {@render header()}
          <DropdownMenu.Separator />
        {/if}
        {#each groups as group, i (i)}
          {#if i > 0}<DropdownMenu.Separator />{/if}
          <DropdownMenu.Group>
            {#each group as action (action.label)}
              <DropdownMenu.Item
                variant={action.destructive ? 'destructive' : 'default'}
                disabled={action.disabled}
                onSelect={action.run}
              >
                <action.icon
                  class={action.busy ? 'animate-spin motion-reduce:animate-none' : undefined}
                />
                {action.label}
              </DropdownMenu.Item>
            {/each}
          </DropdownMenu.Group>
        {/each}
      </DropdownMenu.Content>
    {/snippet}
  </LazyDropdownMenu>
{/if}

{#if mounted && isCompact()}
  <LazyOverlay active={open} load={loadRowActionSheet} onError={() => setOpen(false)}>
    {#snippet children(RowActionSheet)}
      <RowActionSheet
        bind:open={() => open, setOpen}
        {groups}
        {header}
        {nested}
        class={sheetClass}
        title={sheetTitle}
        description={sheetDescription}
        {onCloseAutoFocus}
      />
    {/snippet}
  </LazyOverlay>
{/if}
