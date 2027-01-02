<script lang="ts">
  import { cn } from '#lib/utils.js';
  import { Textarea } from '#lib/components/ui/textarea/index.js';
  import type { ComponentProps } from 'svelte';

  let {
    ref = $bindable(null),
    value = $bindable(),
    class: className,
    ...props
  }: ComponentProps<typeof Textarea> = $props();
</script>

<Textarea
  bind:ref
  data-slot="input-group-control"
  class={cn(
    // The group around it draws the focus ring.
    'flex-1 resize-none rounded-none border-0 bg-transparent py-2 shadow-none ring-0 focus-visible:ring-0 focus-visible:outline-hidden aria-invalid:ring-0',
    className
  )}
  bind:value
  {...props}
/>
