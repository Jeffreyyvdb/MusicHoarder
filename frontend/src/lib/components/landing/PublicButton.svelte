<script lang="ts">
  import { clsx } from 'clsx';
  import type { HTMLAnchorAttributes, HTMLButtonAttributes } from 'svelte/elements';

  export type PublicButtonVariant = 'default' | 'ghost' | 'tinted';
  export type PublicButtonSize = 'sm' | 'pill';

  type BaseProps = {
    variant?: PublicButtonVariant;
    size?: PublicButtonSize;
    busy?: boolean;
    ref?: HTMLButtonElement | HTMLAnchorElement | null;
  };

  export type PublicButtonProps = (HTMLButtonAttributes & HTMLAnchorAttributes) & BaseProps;

  const BASE_CLASSES =
    'focus-visible:border-ring focus-visible:ring-ring/50 border border-transparent bg-clip-padding focus-visible:ring-3 active:not-aria-[haspopup]:scale-[0.97] group/button inline-flex shrink-0 items-center justify-center whitespace-nowrap transition-[color,background-color,border-color,box-shadow,transform,opacity] duration-[120ms] ease-out focus-visible:outline-hidden select-none disabled:pointer-events-none disabled:opacity-50 aria-disabled:cursor-not-allowed aria-disabled:opacity-50 [&_svg]:pointer-events-none [&_svg]:shrink-0';

  const VARIANT_CLASSES: Record<PublicButtonVariant, string> = {
    default: 'bg-primary text-primary-foreground hover:bg-primary/90',
    ghost:
      'hover:bg-muted hover:text-foreground aria-expanded:bg-muted aria-expanded:text-foreground',
    tinted: 'bg-primary/12 text-primary hover:bg-primary/18 aria-expanded:bg-primary/18'
  };

  const SIZE_CLASSES: Record<PublicButtonSize, string> = {
    sm: "gap-1 text-[0.8rem] font-medium [&_svg:not([class*='size-'])]:size-3.5",
    pill: "h-11 gap-2 rounded-full px-5 text-headline font-semibold [&_svg:not([class*='size-'])]:size-5"
  };

  let {
    class: className = '',
    variant = 'default',
    size = 'sm',
    ref = $bindable(null),
    href = undefined,
    type = 'button',
    disabled,
    busy = false,
    onclick,
    children,
    ...restProps
  }: PublicButtonProps = $props();

  const extraClass = $derived(typeof className === 'string' ? className : '');
  const smDefaults = $derived(
    size === 'sm'
      ? clsx(
          !/(?:^|\s)h-/.test(extraClass) && 'h-7',
          !/(?:^|\s)px-/.test(extraClass) && 'px-2.5',
          !/(?:^|\s)rounded-/.test(extraClass) && 'rounded-[min(var(--radius-md),12px)]'
        )
      : ''
  );

  const classes = $derived(
    clsx(BASE_CLASSES, VARIANT_CLASSES[variant], SIZE_CLASSES[size], smDefaults, className)
  );

  function suppressClick(event: MouseEvent) {
    event.preventDefault();
    event.stopPropagation();
  }
</script>

{#if href}
  <a
    bind:this={ref}
    data-slot="button"
    data-variant={variant}
    class={classes}
    href={disabled || busy ? undefined : href}
    aria-disabled={disabled || busy ? 'true' : undefined}
    aria-busy={busy ? 'true' : undefined}
    role={disabled || busy ? 'link' : undefined}
    tabindex={busy ? 0 : disabled ? -1 : undefined}
    onclick={disabled || busy ? suppressClick : onclick}
    {...restProps}
  >
    {@render children?.()}
  </a>
{:else}
  <button
    bind:this={ref}
    data-slot="button"
    data-variant={variant}
    class={classes}
    {type}
    disabled={busy ? undefined : disabled}
    aria-disabled={busy ? 'true' : undefined}
    aria-busy={busy ? 'true' : undefined}
    onclick={busy ? suppressClick : onclick}
    {...restProps}
  >
    {@render children?.()}
  </button>
{/if}
