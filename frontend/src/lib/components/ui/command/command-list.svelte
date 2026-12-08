<script lang="ts">
  import { Command as CommandPrimitive } from 'bits-ui';
  import { cn } from '#lib/utils.js';
  import CommandViewport from './command-viewport.svelte';

  let {
    ref = $bindable(null),
    class: className,
    children,
    child,
    viewportProps,
    ...restProps
  }: CommandPrimitive.ListProps & {
    viewportProps?: CommandPrimitive.ViewportProps;
  } = $props();
</script>

{#if child}
  <CommandPrimitive.List
    bind:ref
    data-slot="command-list"
    class={cn(
      'no-scrollbar max-h-72 scroll-py-1 overflow-x-hidden overflow-y-auto overscroll-contain focus-visible:outline-hidden',
      className
    )}
    {child}
    {...restProps}
  />
{:else}
  <CommandPrimitive.List
    bind:ref
    data-slot="command-list"
    class={cn(
      'no-scrollbar max-h-72 scroll-py-1 overflow-x-hidden overflow-y-auto overscroll-contain focus-visible:outline-hidden',
      className
    )}
    {...restProps}
  >
    <CommandViewport {...viewportProps}>
      {@render children?.()}
    </CommandViewport>
  </CommandPrimitive.List>
{/if}
