<script lang="ts">
  import { cn, type WithElementRef, type WithoutChildren } from '#lib/utils.js';
  import GlassField from '#lib/glass/GlassField.svelte';
  import type { HTMLTextareaAttributes } from 'svelte/elements';

  let {
    ref = $bindable(null),
    value = $bindable(),
    class: className,
    'data-slot': dataSlot = 'textarea',
    ...restProps
  }: WithoutChildren<WithElementRef<HTMLTextareaAttributes>> = $props();
</script>

{#snippet field(extraClass: string)}
  <textarea
    bind:this={ref}
    data-slot={dataSlot}
    class={cn(
      'bg-input focus-visible:border-ring focus-visible:ring-ring/50 aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 aria-invalid:border-destructive dark:aria-invalid:border-destructive/50 placeholder:text-muted-foreground border-control-border flex field-sizing-content min-h-16 w-full rounded-lg border px-3 py-2.5 text-base transition-colors focus-visible:ring-3 focus-visible:outline-hidden disabled:cursor-not-allowed disabled:opacity-50 aria-invalid:ring-3 md:px-2.5 md:py-2 md:text-sm',
      extraClass
    )}
    bind:value
    {...restProps}></textarea>
{/snippet}

{#if dataSlot === 'textarea'}
  <GlassField class={className} control={field} />
{:else}
  {@render field(cn(className))}
{/if}
