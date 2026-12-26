<script lang="ts">
  import { Star } from '@lucide/svelte';
  import type { ClassValue } from 'svelte/elements';
  import { cn } from '#lib/utils.ts';

  type Props = {
    /** Current 1–5 star rating, or null/undefined when unrated. */
    value: number | null | undefined;
    /** Called with 1–5 or null (clicking the active star clears the rating). */
    onchange?: (rating: number | null) => void;
    disabled?: boolean;
    readonly?: boolean;
    size?: 'xs' | 'sm' | 'md';
    /** Accessible group label (e.g. "Rate Song Title"). */
    label?: string;
    class?: ClassValue;
  };

  const {
    value,
    onchange,
    disabled = false,
    readonly = false,
    size = 'sm',
    label = 'Track rating',
    class: className
  }: Props = $props();

  const STARS = [1, 2, 3, 4, 5] as const;

  let hovered = $state<number | null>(null);
  const current = $derived(typeof value === 'number' && value >= 1 && value <= 5 ? value : null);
  const activeCount = $derived(hovered ?? current ?? 0);

  const buttonSizeClass = $derived(
    size === 'md'
      ? 'size-7 pointer-coarse:size-9'
      : size === 'xs'
        ? 'size-6'
        : 'size-6 pointer-coarse:size-8'
  );
  const iconSizeClass = $derived(size === 'md' ? 'size-5' : size === 'xs' ? 'size-3.5' : 'size-4');

  function select(star: number, e: MouseEvent) {
    e.stopPropagation();
    if (disabled || readonly) return;
    onchange?.(current === star ? null : star);
  }
</script>

{#if readonly}
  <span
    role="img"
    aria-label={current ? `${current} out of 5 stars` : 'Unrated'}
    class={cn('inline-flex items-center gap-0.5', className)}
  >
    {#each STARS as star (star)}
      {@const filled = star <= (current ?? 0)}
      <Star
        aria-hidden="true"
        class={cn(
          iconSizeClass,
          filled ? 'fill-amber-400 text-amber-400' : 'text-muted-foreground-dim'
        )}
      />
    {/each}
  </span>
{:else}
  <div
    role="group"
    aria-label={label}
    class={cn('inline-flex items-center', className)}
    onpointerleave={() => (hovered = null)}
  >
    {#each STARS as star (star)}
      {@const filled = star <= activeCount}
      {@const selected = current === star}
      <!-- oxlint-disable-next-line local/no-dynamic-aria-label-with-pressed -- per-star label is fixed ("1 star".."5 stars") and never changes with pressed state -->
      <button
        type="button"
        {disabled}
        aria-label={star === 1 ? '1 star' : `${star} stars`}
        aria-pressed={selected}
        title={selected ? 'Clear rating' : `Rate ${star} ${star === 1 ? 'star' : 'stars'}`}
        onclick={(e) => select(star, e)}
        onkeydown={(e) => e.stopPropagation()}
        onpointerenter={() => {
          if (!disabled) hovered = star;
        }}
        class={cn(
          'focus-visible:ring-ring inline-flex shrink-0 items-center justify-center rounded-sm transition-transform duration-100 focus-visible:ring-2 focus-visible:outline-hidden enabled:cursor-pointer enabled:active:scale-90 disabled:cursor-not-allowed disabled:opacity-40',
          buttonSizeClass
        )}
      >
        <Star
          aria-hidden="true"
          class={cn(
            iconSizeClass,
            'transition-colors duration-100',
            filled
              ? 'fill-amber-400 text-amber-400'
              : 'text-muted-foreground-dim hover:text-amber-400'
          )}
        />
      </button>
    {/each}
  </div>
{/if}
