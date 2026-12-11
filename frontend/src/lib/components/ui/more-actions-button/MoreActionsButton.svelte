<script lang="ts">
  import { Ellipsis } from '@lucide/svelte';
  import type { ClassValue, HTMLButtonAttributes } from 'svelte/elements';
  import { cn } from '#lib/utils.ts';

  type Props = {
    /** Descriptive accessible name, e.g. `More actions for Circles` or `More actions`. */
    label: string;
    /** Whether the controlled menu is currently open for this trigger. */
    expanded?: boolean;
    /** Extra classes for positioning or surface contrast. */
    class?: ClassValue;
    /** Extra classes for the ellipsis icon (defaults to `size-4`). */
    iconClass?: ClassValue;
    onclick: (e: MouseEvent & { currentTarget: HTMLButtonElement }) => void;
  } & Omit<
    HTMLButtonAttributes,
    'type' | 'aria-label' | 'aria-haspopup' | 'aria-expanded' | 'class' | 'onclick'
  >;

  const {
    label,
    expanded = false,
    class: className,
    iconClass,
    onclick,
    ...restProps
  }: Props = $props();
</script>

<button
  type="button"
  aria-label={label}
  aria-haspopup="menu"
  aria-expanded={expanded}
  {onclick}
  class={cn(
    'text-muted-foreground hover:text-foreground hover:bg-secondary focus-visible:ring-ring grid size-9 shrink-0 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
    className
  )}
  {...restProps}
>
  <Ellipsis class={cn('size-4', iconClass)} aria-hidden="true" />
</button>
