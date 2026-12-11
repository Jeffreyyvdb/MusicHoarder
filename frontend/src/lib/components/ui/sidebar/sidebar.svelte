<script lang="ts">
  import { cn, type WithElementRef } from '#lib/utils.js';
  import type { HTMLAttributes } from 'svelte/elements';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { panelGlass } from '#lib/glass/surfaces.ts';
  import { useSidebar } from './context.svelte.js';

  let {
    ref = $bindable(null),
    side = 'left',
    variant = 'sidebar',
    collapsible = 'offcanvas',
    class: className,
    children,
    ...restProps
  }: WithElementRef<HTMLAttributes<HTMLDivElement>> & {
    side?: 'left' | 'right';
    variant?: 'sidebar' | 'floating' | 'inset';
    collapsible?: 'offcanvas' | 'icon' | 'none';
  } = $props();

  const sidebar = useSidebar();
  let containerRef = $state<HTMLDivElement | null>(null);
  const isOffcanvasCollapsed = $derived(
    collapsible === 'offcanvas' && sidebar.state === 'collapsed'
  );

  // Move focus back to the trigger before `inert` is applied to the DOM so the browser does not
  // drop focus onto `document.body` when the sidebar is collapsed from inside it (e.g. Cmd/Ctrl+B).
  $effect.pre(() => {
    if (isOffcanvasCollapsed) {
      sidebar.restoreFocusIfContained(containerRef);
    }
  });

  // No mobile branch: below md the app has no sidebar at all (the tab bar, the hubs and each
  // page's nav bar replace it — AppSidebarV2 renders nothing there and SidebarState.toggle() is a
  // no-op), so the shadcn off-canvas Sheet and its swipe-to-dismiss were unreachable and removed.
</script>

{#if collapsible === 'none'}
  <div
    class={cn(
      'bg-sidebar text-sidebar-foreground flex h-full w-(--sidebar-width) flex-col',
      className
    )}
    bind:this={ref}
    {...restProps}
  >
    {@render children?.()}
  </div>
{:else}
  <div
    bind:this={ref}
    class="text-sidebar-foreground group peer hidden md:block"
    data-state={sidebar.state}
    data-collapsible={sidebar.state === 'collapsed' ? collapsible : ''}
    data-variant={variant}
    data-side={side}
    data-slot="sidebar"
  >
    <!-- This is what handles the sidebar gap on desktop -->
    <div
      data-slot="sidebar-gap"
      class={cn(
        'relative w-(--sidebar-width) bg-transparent transition-[width] duration-200 ease-linear',
        'group-data-[collapsible=offcanvas]:w-0',
        'group-data-[side=right]:rotate-180',
        variant === 'floating' || variant === 'inset'
          ? 'group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+(--spacing(4)))]'
          : 'group-data-[collapsible=icon]:w-(--sidebar-width-icon)'
      )}
    ></div>
    <div
      bind:this={containerRef}
      id={sidebar.contentId}
      inert={isOffcanvasCollapsed || undefined}
      data-slot="sidebar-container"
      class={cn(
        'fixed inset-y-0 z-10 hidden h-svh w-(--sidebar-width) transition-[left,right,width] duration-200 ease-linear md:flex',
        side === 'left'
          ? 'start-0 group-data-[collapsible=offcanvas]:start-[calc(var(--sidebar-width)*-1)]'
          : 'end-0 group-data-[collapsible=offcanvas]:end-[calc(var(--sidebar-width)*-1)]',
        // Adjust the padding for floating and inset variants.
        variant === 'floating' || variant === 'inset'
          ? 'p-2 group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+(--spacing(4))+2px)]'
          : 'group-data-[collapsible=icon]:w-(--sidebar-width-icon) group-data-[side=left]:border-e group-data-[side=right]:border-s',
        className
      )}
      {...restProps}
    >
      <div
        data-sidebar="sidebar"
        data-slot="sidebar-inner"
        class="mh-glass bg-sidebar group-data-[variant=floating]:bg-sidebar/70 group-data-[variant=floating]:ring-sidebar-border flex size-full flex-col [--mh-glass-solid:var(--sidebar)] group-data-[variant=floating]:overflow-hidden group-data-[variant=floating]:rounded-2xl group-data-[variant=floating]:shadow-[0_4px_24px_oklch(0%_0_0/0.08)] group-data-[variant=floating]:ring-1 group-data-[variant=floating]:backdrop-blur-xl group-data-[variant=floating]:backdrop-saturate-150 dark:group-data-[variant=floating]:shadow-[0_4px_20px_rgba(0,0,0,0.35)]"
        {@attach glassSurface(panelGlass)}
      >
        {@render children?.()}
      </div>
    </div>
  </div>
{/if}
