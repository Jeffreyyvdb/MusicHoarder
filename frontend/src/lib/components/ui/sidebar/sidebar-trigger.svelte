<script lang="ts">
  import { Button } from '#lib/components/ui/button/index.js';
  import PanelLeftIcon from '@lucide/svelte/icons/panel-left';
  import { cn } from '#lib/utils.js';
  import type { ComponentProps } from 'svelte';
  import { useSidebar } from './context.svelte.js';

  let {
    ref = $bindable(null),
    class: className,
    onclick,
    ...restProps
  }: ComponentProps<typeof Button> & {
    onclick?: (e: MouseEvent) => void;
  } = $props();

  const sidebar = useSidebar();

  $effect(() => {
    const el = ref ?? null;
    sidebar.triggerEl = el;
    return () => {
      if (sidebar.triggerEl === el) {
        sidebar.triggerEl = null;
      }
    };
  });
</script>

<Button
  bind:ref
  data-sidebar="trigger"
  data-slot="sidebar-trigger"
  variant="ghost"
  size="icon"
  class={cn('cn-sidebar-trigger', className)}
  type="button"
  aria-expanded={sidebar.open}
  aria-controls={sidebar.contentId}
  onclick={(e) => {
    onclick?.(e);
    sidebar.toggle();
  }}
  {...restProps}
>
  <PanelLeftIcon />
  <span class="sr-only">Toggle Sidebar</span>
</Button>
