<script lang="ts">
  import { Dialog as DialogPrimitive } from 'bits-ui';
  import DialogPortal from './dialog-portal.svelte';
  import type { Snippet } from 'svelte';
  import * as Dialog from './index.js';
  import { cn, type WithoutChildrenOrChild } from '#lib/utils.js';
  import type { ComponentProps } from 'svelte';
  import { Button } from '#lib/components/ui/button/index.js';
  import XIcon from '@lucide/svelte/icons/x';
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
    portalProps,
    overlayClass,
    children,
    showCloseButton = true,
    bodyClass,
    ...restProps
  }: WithoutChildrenOrChild<DialogPrimitive.ContentProps> & {
    portalProps?: WithoutChildrenOrChild<ComponentProps<typeof DialogPortal>>;
    /**
     * Classes for the overlay — chiefly a z-index, for a dialog that must stack above the
     * default z-50 (the ladder: sheets 50, Now Playing 60, its nested sheets 70, the command
     * palette 75, alerts 80). Pass the same z-index in `class` for the content.
     */
    overlayClass?: string;
    children: Snippet;
    showCloseButton?: boolean;
    /**
     * Under the Glass theme only: classes for the body the children sit in. The glass draws past
     * the pane's edge, so the pane is never the scroll box; the body is (`grid gap-4 p-4` here,
     * the pane's own layout with the theme off).
     */
    bodyClass?: string;
  } = $props();
</script>

<DialogPortal {...portalProps}>
  <Dialog.Overlay class={overlayClass} {@attach glassSkip()} />
  <DialogPrimitive.Content
    bind:ref
    data-slot="dialog-content"
    data-elevated=""
    class={cn(
      'bg-popover text-popover-foreground data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 data-closed:zoom-out-95 data-open:zoom-in-95 ring-foreground/10 fixed top-1/2 left-1/2 z-50 grid max-h-[85svh] w-full max-w-[calc(100%-2rem)] -translate-x-1/2 -translate-y-1/2 gap-4 overflow-y-auto overscroll-contain rounded-xl p-4 text-sm shadow-[0_10px_40px_rgb(0_0_0/0.18)] ring-1 duration-100 focus-visible:outline-hidden md:max-w-sm',
      className,
      glassOverlay.on && ['flex flex-col gap-0 p-0', PANE_CLASS]
    )}
    {...restProps}
    {@attach glassPane()}
  >
    {#if glassOverlay.on}
      <span aria-hidden="true" class={PANE_SHADOW_CLASS}></span>
      <div data-slot="dialog-body" class={cn('grid gap-4 p-4', PANE_BODY_CLASS, bodyClass)}>
        {@render children?.()}
      </div>
    {:else}
      {@render children?.()}
    {/if}
    {#if showCloseButton}
      <DialogPrimitive.Close data-slot="dialog-close">
        {#snippet child({ props })}
          <Button
            variant="ghost"
            class="absolute top-2 right-2 rounded-full after:absolute after:-inset-1.5"
            size="icon"
            {...props}
          >
            <XIcon />
            <span class="sr-only">Close</span>
          </Button>
        {/snippet}
      </DialogPrimitive.Close>
    {/if}
  </DialogPrimitive.Content>
</DialogPortal>
