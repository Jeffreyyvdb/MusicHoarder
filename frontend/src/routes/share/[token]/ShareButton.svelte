<script lang="ts">
  import type { Snippet } from 'svelte';

  type Props = {
    class?: string;
    busy?: boolean;
    onclick?: (event: MouseEvent) => void;
    children?: Snippet;
  };

  const { class: className, busy = false, onclick, children }: Props = $props();

  function suppressClick(event: MouseEvent) {
    event.preventDefault();
    event.stopPropagation();
  }
</script>

<button
  type="button"
  data-slot="button"
  data-variant="gray"
  class={[
    "focus-ring bg-secondary text-foreground hover:bg-secondary-hover hover:text-foreground inline-flex shrink-0 items-center justify-center rounded-full border border-transparent text-sm font-medium whitespace-nowrap transition-[color,background-color,border-color,box-shadow,transform,opacity] duration-[120ms] ease-out select-none active:not-aria-[haspopup]:scale-[0.97] disabled:pointer-events-none disabled:opacity-50 aria-disabled:cursor-not-allowed aria-disabled:opacity-50 [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4",
    className
  ]}
  aria-disabled={busy ? 'true' : undefined}
  aria-busy={busy ? 'true' : undefined}
  onclick={busy ? suppressClick : onclick}
>
  {@render children?.()}
</button>
