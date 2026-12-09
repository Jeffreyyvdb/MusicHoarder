<script lang="ts">
  import { cn, type WithElementRef } from '#lib/utils.js';
  import type { HTMLAttributes } from 'svelte/elements';
  import { getTableContext } from './context.ts';

  type Props = WithElementRef<HTMLAttributes<HTMLElement>> & {
    visuallyHidden?: boolean;
  };

  let {
    ref = $bindable(null),
    id,
    visuallyHidden = false,
    class: className,
    children,
    ...restProps
  }: Props = $props();

  const tableContext = getTableContext();
</script>

<caption
  bind:this={ref}
  id={id ?? tableContext?.captionId}
  data-slot="table-caption"
  class={cn(visuallyHidden ? 'sr-only' : 'text-muted-foreground mt-4 text-sm', className)}
  {...restProps}
>
  {@render children?.()}
</caption>
