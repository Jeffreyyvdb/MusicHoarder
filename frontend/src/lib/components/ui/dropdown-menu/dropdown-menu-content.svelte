<script lang="ts">
  import { cn, type WithoutChildrenOrChild } from '#lib/utils.js';
  import DropdownMenuPortal from './dropdown-menu-portal.svelte';
  import { DropdownMenu as DropdownMenuPrimitive } from 'bits-ui';
  import type { ComponentProps } from 'svelte';
  import { glassSubMenu, useGlassMenu } from '#lib/glass/glass-menu.svelte.ts';
  import { glassLibrary } from '#lib/glass/glass.svelte.ts';

  let {
    ref = $bindable(null),
    sideOffset,
    align = 'start',
    portalProps,
    class: className,
    children,
    detached = false,
    ...restProps
  }: DropdownMenuPrimitive.ContentProps & {
    portalProps?: WithoutChildrenOrChild<ComponentProps<typeof DropdownMenuPortal>>;
    /**
     * The menu's trigger is hidden and the menu opens at a point (`customAnchor`). The glass grows
     * a menu out of its trigger, and a hidden trigger has no box to grow from, so under the Glass
     * theme this menu is a glass card instead, like a submenu.
     */
    detached?: boolean;
  } = $props();

  const menu = useGlassMenu();
  const glass = $derived(menu?.current);
  const library = $derived(glassLibrary());
</script>

{#if library && glass?.on && !detached}
  <!-- The Glass theme: the library's popup content (GlassDropdownMenuContent's markup) on bits-ui's
       element. The glass forces the content's overflow visible, so the list is what scrolls a menu
       capped by a max height. -->
  <DropdownMenuPortal {...portalProps}>
    <DropdownMenuPrimitive.Content bind:ref sideOffset={sideOffset ?? 12} {align} {...restProps}>
      {#snippet child({ props, wrapperProps })}
        <div {...wrapperProps}>
          <div
            {...props}
            data-slot="dropdown-menu-content"
            data-glass-menu=""
            data-glass-popup=""
            data-glass-skip=""
            data-open={props['data-state'] === 'open' ? '' : undefined}
            data-closed={props['data-state'] === 'closed' ? '' : undefined}
            class={cn(
              'group/glass relative z-50 flex min-w-44 flex-col rounded-3xl p-1.5 text-[0.9375rem] text-neutral-900 outline-none data-[glass-tone=dark]:text-white data-[glass-tone=light]:text-neutral-900',
              className
            )}
            {@attach library.glassMenuContent(glass)}
          >
            <library.GlassPopupSurface popup={glass.popup} />
            <div
              data-glass-list=""
              class="flex min-h-0 flex-col overflow-x-hidden overflow-y-auto overscroll-contain"
              {@attach library.glassQueue}
            >
              {@render children?.()}
            </div>
          </div>
        </div>
      {/snippet}
    </DropdownMenuPrimitive.Content>
  </DropdownMenuPortal>
{:else}
  <DropdownMenuPortal {...portalProps}>
    <DropdownMenuPrimitive.Content
      bind:ref
      data-slot="dropdown-menu-content"
      sideOffset={sideOffset ?? 4}
      {align}
      class={cn(
        'data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 data-closed:zoom-out-95 data-open:zoom-in-95 data-[side=bottom]:slide-in-from-top-2 data-[side=left]:slide-in-from-right-2 data-[side=right]:slide-in-from-left-2 data-[side=top]:slide-in-from-bottom-2 ring-foreground/10 bg-popover text-popover-foreground data-[side=inline-start]:slide-in-from-right-2 data-[side=inline-end]:slide-in-from-left-2 z-50 w-(--bits-dropdown-menu-anchor-width) min-w-32 origin-(--bits-floating-transform-origin) overflow-x-hidden overflow-y-auto overscroll-contain rounded-xl p-1 shadow-[0_10px_40px_rgb(0_0_0/0.18)] ring-1 duration-100 focus-visible:outline-hidden data-closed:overflow-hidden pointer-coarse:min-w-60',
        glass?.on &&
          'rounded-3xl p-1.5 ring-0 data-[glass-tone=dark]:text-white data-[glass-tone=light]:text-neutral-900',
        className
      )}
      {children}
      {...restProps}
      data-glass-keep-shadow={glass?.on ? '' : undefined}
      {@attach glassSubMenu(menu)}
    />
  </DropdownMenuPortal>
{/if}
