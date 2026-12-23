<script lang="ts">
  import { clsx } from 'clsx';
  import type { HTMLAnchorAttributes, HTMLButtonAttributes } from 'svelte/elements';

  export type PublicButtonVariant = 'default' | 'gray' | 'ghost' | 'tinted';
  export type PublicButtonSize = 'default' | 'sm' | 'pill';

  type BaseProps = {
    variant?: PublicButtonVariant;
    size?: PublicButtonSize;
    busy?: boolean;
    ref?: HTMLButtonElement | HTMLAnchorElement | null;
  };

  export type PublicButtonProps = (HTMLButtonAttributes & HTMLAnchorAttributes) & BaseProps;

  const BASE_CLASSES =
    'focus-ring border border-transparent bg-clip-padding active:not-aria-[haspopup]:scale-[0.97] group/button inline-flex max-w-full shrink-0 items-center justify-center transition-[color,background-color,border-color,box-shadow,transform,opacity] duration-[120ms] ease-out select-none disabled:pointer-events-none disabled:opacity-50 aria-disabled:cursor-not-allowed aria-disabled:opacity-50 [&_svg]:pointer-events-none [&_svg]:shrink-0';

  const VARIANT_CLASSES: Record<PublicButtonVariant, string> = {
    default: 'bg-primary text-primary-foreground hover:bg-primary/90',
    gray: 'border-transparent bg-secondary text-foreground hover:bg-secondary-hover hover:text-foreground aria-expanded:bg-secondary-hover aria-expanded:text-foreground',
    ghost: 'hover:bg-muted aria-expanded:bg-muted',
    tinted: 'bg-primary/12 text-primary hover:bg-primary/18 aria-expanded:bg-primary/18'
  };

  const SIZE_CLASSES: Record<PublicButtonSize, string> = {
    default: "gap-1.5 [&_svg:not([class*='size-'])]:size-4",
    sm: "gap-1 text-[0.8rem] font-medium [&_svg:not([class*='size-'])]:size-3.5",
    pill: "min-h-11 h-auto gap-2 rounded-full px-5 py-2 text-headline font-semibold [&_svg:not([class*='size-'])]:size-5"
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
  const whitespaceDefault = $derived(
    !/(?:^|\s)whitespace-/.test(extraClass)
      ? clsx(
          'whitespace-normal',
          !/(?:^|\s)text-(?:left|center|right|justify|start|end)\b/.test(extraClass) &&
            'text-center'
        )
      : ''
  );
  const ghostTextDefaults = $derived(
    variant === 'ghost'
      ? clsx(
          !/(?:^|\s)hover:text-/.test(extraClass) && 'hover:text-foreground',
          !/(?:^|\s)aria-expanded:text-/.test(extraClass) && 'aria-expanded:text-foreground'
        )
      : ''
  );
  const defaultSizeDefaults = $derived(
    size === 'default'
      ? clsx(
          !/(?:^|\s)(?:min-)?h-/.test(extraClass) && 'min-h-8 h-auto',
          !/(?:^|\s)px-/.test(extraClass) && 'px-2.5',
          !/(?:^|\s)p(?:y)?-/.test(extraClass) && 'py-1',
          !/(?:^|\s)rounded-/.test(extraClass) && 'rounded-lg',
          !/(?:^|\s)text-(?:large-title|title-|headline|body|callout|subheadline|footnote|caption-|nav|xs|sm|base|lg|xl|\d|\[)/.test(
            extraClass
          ) && 'text-sm',
          !/(?:^|\s)(?:font-(?:thin|extralight|light|normal|medium|semibold|bold|extrabold|black)|text-(?:headline|title-|large-title))/.test(
            extraClass
          ) && 'font-medium'
        )
      : ''
  );
  const smDefaults = $derived(
    size === 'sm'
      ? clsx(
          !/(?:^|\s)(?:min-)?h-/.test(extraClass) && 'min-h-7 h-auto',
          !/(?:^|\s)px-/.test(extraClass) && 'px-2.5',
          !/(?:^|\s)p(?:y)?-/.test(extraClass) && 'py-1',
          !/(?:^|\s)rounded-/.test(extraClass) && 'rounded-[min(var(--radius-md),12px)]'
        )
      : ''
  );

  const classes = $derived(
    clsx(
      BASE_CLASSES,
      whitespaceDefault,
      VARIANT_CLASSES[variant],
      ghostTextDefaults,
      SIZE_CLASSES[size],
      defaultSizeDefaults,
      smDefaults,
      className
    )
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
