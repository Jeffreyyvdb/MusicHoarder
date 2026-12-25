<script lang="ts">
  import { Progress as ProgressPrimitive } from 'bits-ui';
  import { cn, type WithoutChildrenOrChild } from '#lib/utils.js';
  import { glassTrack } from '#lib/glass/glass-controls.svelte.ts';

  let {
    ref = $bindable(null),
    class: className,
    max = 100,
    value,
    ...restProps
  }: WithoutChildrenOrChild<ProgressPrimitive.RootProps> = $props();
</script>

<ProgressPrimitive.Root
  bind:ref
  data-slot="progress"
  class={cn(
    'bg-muted border-slider-track relative flex h-1.5 w-full items-center overflow-x-hidden rounded-full border forced-colors:border-[CanvasText]',
    className
  )}
  {value}
  {max}
  {...restProps}
  {@attach glassTrack(() => (value ?? 0) / (max || 1))}
>
  <div
    data-slot="progress-indicator"
    class="bg-primary size-full flex-1 transition-transform duration-300 ease-out motion-reduce:transition-none forced-colors:bg-[Highlight]"
    style="transform: translateX(-{100 - (100 * (value ?? 0)) / (max ?? 1)}%)"
  ></div>
</ProgressPrimitive.Root>
