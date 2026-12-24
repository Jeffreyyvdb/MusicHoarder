<script lang="ts">
  import { Popover as PopoverPrimitive } from 'bits-ui';
  import PopoverPortal from './popover-portal.svelte';
  import { cn, type WithoutChildrenOrChild } from '#lib/utils.js';
  import type { ComponentProps } from 'svelte';
  import { glassOverlay, glassPane } from '#lib/glass/glass-overlay.svelte.ts';

  let {
    ref = $bindable(null),
    class: className,
    align = 'center',
    sideOffset = 4,
    portalProps,
    ...restProps
  }: PopoverPrimitive.ContentProps & {
    portalProps?: WithoutChildrenOrChild<ComponentProps<typeof PopoverPortal>>;
  } = $props();
</script>

<PopoverPortal {...portalProps}>
  <PopoverPrimitive.Content
    bind:ref
    data-slot="popover-content"
    data-elevated=""
    {align}
    {sideOffset}
    class={cn(
      'bg-popover text-popover-foreground data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 data-closed:zoom-out-95 data-open:zoom-in-95 data-[side=bottom]:slide-in-from-top-2 data-[side=left]:slide-in-from-right-2 data-[side=right]:slide-in-from-left-2 data-[side=top]:slide-in-from-bottom-2 ring-foreground/10 z-50 w-72 origin-(--bits-floating-transform-origin) rounded-xl p-4 shadow-[0_10px_40px_rgb(0_0_0/0.18)] ring-1 duration-100 focus-visible:outline-hidden',
      glassOverlay.on &&
        'rounded-3xl ring-0 data-[glass-tone=dark]:text-white data-[glass-tone=light]:text-neutral-900',
      className
    )}
    {...restProps}
    data-glass-keep-shadow={glassOverlay.on ? '' : undefined}
    {@attach glassPane()}
  />
</PopoverPortal>
