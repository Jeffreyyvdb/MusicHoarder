<script lang="ts">
  import type { Snippet } from 'svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { avatar } from '#lib/components/v2/AccountAvatar.svelte';
  import { loadAccountPanel, prefetchOnIntent } from '#lib/lazy-views.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    open?: boolean;
    triggerEl?: HTMLElement | null;
    label: string;
    name: string;
    email: string;
    class?: string;
    onCloseAutoFocus?: (event: Event) => void;
    children: Snippet;
  };

  let {
    open = $bindable(false),
    triggerEl = $bindable<HTMLElement | null>(null),
    label,
    name,
    email,
    class: className,
    onCloseAutoFocus,
    children
  }: Props = $props();
</script>

<DropdownMenu.Root bind:open>
  <DropdownMenu.Trigger
    bind:ref={triggerEl}
    {...prefetchOnIntent(loadAccountPanel)}
    aria-label={label}
    class={cn(
      'rr-block grid size-8 shrink-0 place-items-center rounded-full focus-visible:outline-hidden',
      'focus-visible:ring-ring focus-visible:ring-2',
      className
    )}
  >
    {@render avatar(name, email, 'size-7 text-nav-xs')}
  </DropdownMenu.Trigger>
  <DropdownMenu.Content align="end" class="w-72" {onCloseAutoFocus}>
    {@render children()}
  </DropdownMenu.Content>
</DropdownMenu.Root>
