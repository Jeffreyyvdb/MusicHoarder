<script lang="ts">
  import { AlertDialog as AlertDialogPrimitive } from 'bits-ui';
  import AlertDialogPortal from './alert-dialog-portal.svelte';
  import AlertDialogOverlay from './alert-dialog-overlay.svelte';
  import { cn, type WithoutChild, type WithoutChildrenOrChild } from '#lib/utils.js';
  import type { ComponentProps } from 'svelte';
  import {
    glassOverlay,
    glassPane,
    glassSkip,
    PANE_BODY_CLASS,
    PANE_CLASS,
    PANE_SHADOW_CLASS
  } from '#lib/glass/glass-overlay.svelte.ts';

  let {
    ref = $bindable(null),
    class: className,
    size = 'default',
    portalProps,
    children,
    ...restProps
  }: WithoutChild<AlertDialogPrimitive.ContentProps> & {
    size?: 'default' | 'sm';
    portalProps?: WithoutChildrenOrChild<ComponentProps<typeof AlertDialogPortal>>;
  } = $props();
</script>

<AlertDialogPortal {...portalProps}>
  <AlertDialogOverlay {@attach glassSkip()} />
  <AlertDialogPrimitive.Content
    bind:ref
    data-slot="alert-dialog-content"
    data-size={size}
    data-elevated=""
    class={cn(
      'data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 data-closed:zoom-out-95 data-open:zoom-in-95 bg-popover text-popover-foreground ring-foreground/10 group/alert-dialog-content fixed top-1/2 left-1/2 z-[80] grid max-h-[85svh] w-full -translate-x-1/2 -translate-y-1/2 gap-4 overflow-y-auto overscroll-contain rounded-xl p-4 shadow-[0_10px_40px_rgb(0_0_0/0.18)] ring-1 duration-100 focus-visible:outline-hidden data-[size=default]:max-w-xs data-[size=sm]:max-w-xs data-[size=default]:md:max-w-sm',
      className,
      glassOverlay.on && ['flex flex-col gap-0 p-0', PANE_CLASS]
    )}
    {...restProps}
    {@attach glassPane()}
  >
    {#if glassOverlay.on}
      <!-- The glass draws past the pane's edge, so the body scrolls, never the pane. -->
      <span aria-hidden="true" class={PANE_SHADOW_CLASS}></span>
      <div data-slot="alert-dialog-body" class={cn('grid gap-4 p-4', PANE_BODY_CLASS)}>
        {@render children?.()}
      </div>
    {:else}
      {@render children?.()}
    {/if}
  </AlertDialogPrimitive.Content>
</AlertDialogPortal>
