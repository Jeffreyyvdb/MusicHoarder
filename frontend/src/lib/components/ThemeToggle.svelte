<script lang="ts">
  import { Monitor, Moon, Sun } from '@lucide/svelte';
  import { mode, userPrefersMode, setMode } from 'mode-watcher';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    class?: string;
    variant?: 'outline' | 'ghost';
  };
  const { class: className = '', variant = 'ghost' }: Props = $props();

  const themeOptions = [
    { value: 'light' as const, label: 'Light', icon: Sun },
    { value: 'dark' as const, label: 'Dark', icon: Moon },
    { value: 'system' as const, label: 'System', icon: Monitor }
  ];

  const sizeClasses = $derived(variant === 'ghost' ? 'size-9' : 'size-9 shrink-0');
  const outlineClasses = $derived(
    variant === 'outline'
      ? 'border-border bg-background/80 backdrop-blur-sm shadow-sm hover:bg-accent'
      : ''
  );

  function handleModeChange(value: string): void {
    if (value === 'light' || value === 'dark' || value === 'system') {
      setMode(value);
    }
  }
</script>

<DropdownMenu.Root>
  <DropdownMenu.Trigger>
    {#snippet child({ props })}
      <Button
        {...props}
        type="button"
        {variant}
        size="icon"
        class={cn(sizeClasses, outlineClasses, 'transition-colors', className)}
        aria-label="Change theme"
        title="Change theme"
      >
        {#if mode.current === 'dark'}
          <Moon class="text-foreground size-[1.125rem]" aria-hidden="true" />
        {:else}
          <Sun class="text-foreground size-[1.125rem]" aria-hidden="true" />
        {/if}
      </Button>
    {/snippet}
  </DropdownMenu.Trigger>
  <DropdownMenu.Content align="end" class="min-w-36">
    <DropdownMenu.RadioGroup value={userPrefersMode.current} onValueChange={handleModeChange}>
      {#each themeOptions as { value, label, icon: Icon } (value)}
        <DropdownMenu.RadioItem {value}>
          <Icon class="size-4" aria-hidden="true" />
          <span>{label}</span>
        </DropdownMenu.RadioItem>
      {/each}
    </DropdownMenu.RadioGroup>
  </DropdownMenu.Content>
</DropdownMenu.Root>
