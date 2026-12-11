<script lang="ts">
  import { Ellipsis } from '@lucide/svelte';
  import type { Snippet } from 'svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { mediaAppearance, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    open?: boolean;
    onOpenChange?: (open: boolean) => void;
    class?: string;
    children: Snippet;
  };
  let { open = $bindable(false), onOpenChange, class: className, children }: Props = $props();

  const skinForced = useSkinOverride();
</script>

<DropdownMenu.Root bind:open {onOpenChange}>
  <DropdownMenu.Trigger>
    {#snippet child({ props })}
      <Button
        {...props}
        variant="ghost"
        size="icon"
        class={cn(
          'group/more size-11 shrink-0 rounded-full hover:bg-transparent aria-expanded:bg-transparent',
          className
        )}
        aria-label="More"
      >
        <span
          class="bg-secondary group-hover/more:bg-secondary-hover flex size-8 items-center justify-center rounded-full transition-colors"
        >
          <Ellipsis class="size-5" />
        </span>
      </Button>
    {/snippet}
  </DropdownMenu.Trigger>
  <!-- Now Playing's media appearance (dark whatever the app theme; none under the hardware skin).
       z-[70]: above the overlay's z-60. -->
  <DropdownMenu.Content align="end" class={['z-[70] min-w-56', mediaAppearance(skinForced())]}>
    {@render children()}
  </DropdownMenu.Content>
</DropdownMenu.Root>
