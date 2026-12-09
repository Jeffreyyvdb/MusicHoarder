<script lang="ts">
  import type { HTMLTableAttributes } from 'svelte/elements';
  import { cn, type WithElementRef } from '#lib/utils.js';
  import { setTableContext } from './context.ts';

  type Props = WithElementRef<HTMLTableAttributes> & {
    label?: string;
    labelledBy?: string;
    containerClass?: string;
  };

  let {
    ref = $bindable(null),
    label,
    labelledBy,
    containerClass,
    class: className,
    children,
    ...restProps
  }: Props = $props();

  const uid = $props.id();
  const captionId = `${uid}-caption`;
  setTableContext({ captionId });

  const regionLabelledBy = $derived(labelledBy ?? (label ? undefined : captionId));
  const regionLabel = $derived(labelledBy ? undefined : label);
</script>

<!-- svelte-ignore a11y_no_noninteractive_tabindex -->
<div
  data-slot="table-container"
  data-scroll-x
  role="region"
  tabindex="0"
  aria-label={regionLabel}
  aria-labelledby={regionLabelledBy}
  class={cn(
    'focus-visible:outline-ring relative w-full overflow-x-auto overflow-y-hidden focus-visible:outline-2 focus-visible:-outline-offset-2',
    containerClass
  )}
>
  <table
    bind:this={ref}
    data-slot="table"
    class={cn('w-full caption-bottom text-sm', className)}
    {...restProps}
  >
    {@render children?.()}
  </table>
</div>
