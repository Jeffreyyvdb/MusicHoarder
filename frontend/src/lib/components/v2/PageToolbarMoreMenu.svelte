<script lang="ts">
  import type { Snippet } from 'svelte';
  import { Ellipsis } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';

  type Props = {
    open?: boolean;
    triggerRef?: HTMLElement | null;
    triggerClass?: string;
    children: Snippet;
  };

  let {
    open = $bindable(false),
    triggerRef = $bindable<HTMLElement | null>(null),
    triggerClass = '',
    children
  }: Props = $props();
</script>

<DropdownMenu.Root bind:open>
  <DropdownMenu.Trigger bind:ref={triggerRef}>
    {#snippet child({ props })}
      <Button {...props} variant="ghost" size="icon" class={triggerClass} aria-label="More">
        <Ellipsis />
      </Button>
    {/snippet}
  </DropdownMenu.Trigger>
  <DropdownMenu.Content align="end" class="min-w-56">
    {@render children()}
  </DropdownMenu.Content>
</DropdownMenu.Root>
