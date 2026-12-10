<script lang="ts">
  import { tick } from 'svelte';
  import { Check, Monitor, Moon, Sun } from '@lucide/svelte';
  import { clsx } from 'clsx';
  import { mode, userPrefersMode, setMode } from 'mode-watcher';
  import {
    THEME_OPTIONS,
    createThemeMenu,
    type ThemeMode
  } from '#lib/components/theme-toggle-menu.svelte.ts';

  type Props = {
    class?: string;
    variant?: 'outline' | 'ghost';
  };
  const { class: className = '', variant = 'ghost' }: Props = $props();

  const icons = {
    light: Sun,
    dark: Moon,
    system: Monitor
  } as const;

  const uid = $props.id();
  const menuId = `${uid}-theme-menu`;

  let containerEl = $state<HTMLDivElement | null>(null);
  let triggerEl = $state<HTMLButtonElement | null>(null);
  const itemEls: Array<HTMLButtonElement | null> = [];

  // Avoid emitting conflicting unprefixed `inline-flex` / `size-9` utilities when the caller
  // already passes unprefixed `hidden` or `size-*` (no `tailwind-merge` in public bundles).
  const hasUnprefixedHidden = $derived(/(?:^|\s)hidden(?:\s|$)/.test(className));
  const hasUnprefixedSize = $derived(/(?:^|\s)size-/.test(className));

  const variantClasses = $derived(
    variant === 'outline'
      ? 'border-border bg-background/80 backdrop-blur-sm shadow-sm hover:bg-accent'
      : 'border-transparent hover:bg-muted hover:text-foreground aria-expanded:bg-muted aria-expanded:text-foreground'
  );

  const menu = createThemeMenu({
    getCurrentMode: () => userPrefersMode.current as ThemeMode | undefined,
    onSelect: (value) => setMode(value),
    focusItem: (index) => {
      void tick().then(() => {
        itemEls[index]?.focus();
      });
    },
    focusTrigger: () => {
      triggerEl?.focus();
    },
    shouldOpenAbove: () => {
      if (typeof window === 'undefined' || !triggerEl) return false;
      const rect = triggerEl.getBoundingClientRect();
      return window.innerHeight - rect.bottom < 160 && rect.top > window.innerHeight - rect.bottom;
    },
    shouldAlignStart: () => {
      if (typeof window === 'undefined' || !triggerEl) return false;
      const rect = triggerEl.getBoundingClientRect();
      const menuWidth = window.matchMedia?.('(pointer: coarse)').matches ? 248 : 160;
      return rect.right < menuWidth && window.innerWidth - rect.left > rect.right;
    }
  });

  $effect(() => {
    if (!menu.open || typeof document === 'undefined') return;
    function onPointerDown(event: PointerEvent) {
      const target = event.target as Node | null;
      menu.handleOutsidePointerDown(Boolean(target && containerEl?.contains(target)));
    }
    document.addEventListener('pointerdown', onPointerDown, true);
    return () => {
      document.removeEventListener('pointerdown', onPointerDown, true);
    };
  });
</script>

<div
  bind:this={containerEl}
  class={clsx(
    'relative shrink-0',
    !hasUnprefixedHidden && 'inline-flex',
    !hasUnprefixedSize && 'size-9',
    className
  )}
>
  <button
    bind:this={triggerEl}
    type="button"
    class={clsx(
      'focus-visible:border-ring focus-visible:ring-ring/50 inline-flex size-full shrink-0 items-center justify-center rounded-lg border bg-clip-padding whitespace-nowrap transition-colors duration-[120ms] ease-out select-none focus-visible:ring-3 focus-visible:outline-hidden',
      variantClasses
    )}
    aria-label="Change theme"
    title="Change theme"
    aria-haspopup="menu"
    aria-expanded={menu.open}
    aria-controls={menu.open ? menuId : undefined}
    onclick={menu.toggle}
    onkeydown={menu.handleTriggerKeydown}
  >
    {#if mode.current === 'dark'}
      <Moon class="text-foreground size-[1.125rem]" aria-hidden="true" />
    {:else}
      <Sun class="text-foreground size-[1.125rem]" aria-hidden="true" />
    {/if}
  </button>

  {#if menu.open}
    <div
      id={menuId}
      role="menu"
      aria-label="Theme"
      tabindex="-1"
      onkeydown={menu.handleMenuKeydown}
      class={clsx(
        'ring-foreground/10 bg-popover text-popover-foreground absolute z-50 min-w-36 overflow-x-hidden overflow-y-auto overscroll-contain rounded-xl p-1 shadow-[0_10px_40px_rgb(0_0_0/0.18)] ring-1 focus-visible:outline-hidden pointer-coarse:min-w-60',
        menu.alignStart ? 'left-0' : 'right-0',
        menu.openAbove ? 'bottom-full mb-1' : 'top-full mt-1'
      )}
    >
      {#each THEME_OPTIONS as { value, label }, index (value)}
        {@const Icon = icons[value]}
        {@const checked = userPrefersMode.current === value}
        <button
          bind:this={itemEls[index]}
          type="button"
          role="menuitemradio"
          aria-checked={checked}
          tabindex={menu.activeIndex === index ? 0 : -1}
          onclick={() => menu.select(value)}
          class="hover:bg-accent hover:text-accent-foreground focus:bg-accent focus:text-accent-foreground focus-visible:ring-ring pointer-coarse:text-body relative flex w-full cursor-default items-center gap-1.5 rounded-md py-1 pr-8 pl-1.5 text-left text-sm select-none focus:outline-hidden focus-visible:ring-2 focus-visible:ring-inset pointer-coarse:min-h-11 pointer-coarse:gap-3 pointer-coarse:rounded-lg pointer-coarse:px-3 pointer-coarse:py-2 pointer-coarse:pl-10 [&_svg]:pointer-events-none [&_svg]:shrink-0"
        >
          <span
            class="pointer-events-none absolute right-2 flex items-center justify-center pointer-coarse:right-auto pointer-coarse:left-3"
            aria-hidden="true"
          >
            {#if checked}
              <Check class="size-4 pointer-coarse:size-[18px]" strokeWidth={2.5} />
            {/if}
          </span>
          <Icon
            class="size-4 pointer-coarse:order-last pointer-coarse:ml-auto pointer-coarse:size-5"
            aria-hidden="true"
          />
          <span>{label}</span>
        </button>
      {/each}
    </div>
  {/if}
</div>
