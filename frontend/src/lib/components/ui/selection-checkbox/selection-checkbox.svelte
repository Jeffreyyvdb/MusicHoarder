<script lang="ts">
  import { Check } from '@lucide/svelte';
  import type { ClassValue, HTMLAttributes } from 'svelte/elements';
  import { cn } from '#lib/utils.js';

  type Variant = 'square' | 'circular';

  type Props = Omit<HTMLAttributes<HTMLSpanElement>, 'class'> & {
    checked?: boolean;
    indeterminate?: boolean;
    variant?: Variant;
    class?: ClassValue;
    iconClass?: ClassValue;
  };

  let {
    checked = false,
    indeterminate = false,
    variant = 'square',
    class: className,
    iconClass,
    ...restProps
  }: Props = $props();

  const active = $derived(checked || indeterminate);
</script>

<span
  aria-hidden="true"
  data-slot="selection-checkbox"
  data-state={checked ? 'checked' : indeterminate ? 'indeterminate' : 'unchecked'}
  class={cn(
    'grid shrink-0 place-items-center border transition-colors',
    variant === 'circular' ? 'size-5 rounded-full' : 'size-4 rounded-[4px]',
    active
      ? 'border-primary bg-primary text-primary-foreground'
      : variant === 'square'
        ? 'border-control-border hover:border-foreground bg-transparent'
        : 'border-control-border bg-transparent',
    className
  )}
  {...restProps}
>
  {#if checked}
    <Check class={cn('size-3', iconClass)} strokeWidth={3} aria-hidden="true" />
  {:else if indeterminate}
    <span class="bg-primary-foreground h-0.5 w-2 rounded-full"></span>
  {/if}
</span>
