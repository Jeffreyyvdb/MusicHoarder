<script lang="ts">
  import { Heart } from '@lucide/svelte';
  import type { ClassValue } from 'svelte/elements';
  import {
    Button,
    type ButtonProps,
    type ButtonSize,
    type ButtonVariant
  } from '#lib/components/ui/button/index.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    /** Whether the track is currently in favourites. Bound to `aria-pressed`. */
    liked: boolean;
    /** Extra classes for the Heart icon (defaults to `size-4`). */
    iconClass?: ClassValue;
    variant?: ButtonVariant;
    size?: ButtonSize;
    class?: ClassValue;
    /**
     * Sighted hover tooltip. `aria-label` stays static ("Favourite") by default so screen readers
     * announce a consistent name paired with `aria-pressed` instead of an inverted action; callers
     * may pass an override when disabled offline to explain the unavailable state.
     */
    title?: string;
    'aria-label'?: string;
    onclick?: ButtonProps['onclick'];
  } & Omit<
    ButtonProps,
    | 'aria-label'
    | 'aria-pressed'
    | 'children'
    | 'href'
    | 'title'
    | 'variant'
    | 'size'
    | 'class'
    | 'onclick'
  >;

  const {
    liked,
    iconClass = 'size-4',
    variant = 'ghost',
    size = 'icon',
    class: className,
    title,
    'aria-label': ariaLabel,
    onclick,
    ...restProps
  }: Props = $props();

  const resolvedTitle = $derived(title ?? (liked ? 'Remove from favourites' : 'Add to favourites'));
</script>

<!-- oxlint-disable-next-line local/no-dynamic-aria-label-with-pressed -- an override only appends why the button is unavailable offline -->
<Button
  {variant}
  {size}
  aria-label={ariaLabel ?? 'Favourite'}
  aria-pressed={liked}
  title={resolvedTitle}
  class={className}
  {onclick}
  {...restProps}
>
  <Heart class={cn(iconClass)} fill={liked ? 'currentColor' : 'none'} aria-hidden="true" />
</Button>
