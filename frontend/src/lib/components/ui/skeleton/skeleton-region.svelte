<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { HTMLAttributes } from 'svelte/elements';
  import type { LivePoliteness } from '#lib/stores/live-announcer.svelte.ts';
  import type { WithElementRef } from '#lib/utils.ts';
  import { announceSkeletonLoading } from './announce.ts';

  type Props = WithElementRef<Omit<HTMLAttributes<HTMLDivElement>, 'children' | 'role'>> & {
    /** Contextual screen-reader loading label (e.g. `Loading conversations…`). */
    label: string;
    /** Decorative skeleton placeholders hidden from assistive technologies. */
    children: Snippet;
    /** Route the loading announcement through the persistent live region. Defaults to `true`. */
    announce?: boolean;
    /** Optional channel key passed to `liveAnnouncer.announce` to isolate throttling. */
    announceChannel?: string;
    /** Optional minimum interval in ms between announcements on `announceChannel`. */
    throttleMs?: number;
    /** Live-region politeness passed to `liveAnnouncer.announce`. Defaults to `'polite'`. */
    politeness?: LivePoliteness;
    /** Optional classes for the `aria-hidden="true"` wrapper around the skeleton children. */
    contentClass?: string;
  };

  let {
    ref = $bindable(null),
    label,
    children,
    announce = true,
    announceChannel,
    throttleMs,
    politeness = 'polite',
    class: className,
    contentClass,
    ...restProps
  }: Props = $props();

  $effect(() => {
    announceSkeletonLoading({
      announce,
      label,
      politeness,
      channel: announceChannel,
      throttleMs
    });
  });
</script>

<div
  bind:this={ref}
  data-slot="skeleton-region"
  role="status"
  aria-busy="true"
  aria-live={announce ? 'off' : undefined}
  class={className}
  {...restProps}
>
  <span class="sr-only">{label}</span>
  <div aria-hidden="true" class={contentClass}>
    {@render children()}
  </div>
</div>
