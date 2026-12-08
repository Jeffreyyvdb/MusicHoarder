<script lang="ts">
  type Props = {
    targetId: string;
    target?: HTMLElement | null;
    label?: string;
  };
  const { targetId, target = null, label = 'Skip to content' }: Props = $props();

  function handleClick(e: MouseEvent) {
    e.preventDefault();
    const el =
      target ?? (typeof document !== 'undefined' ? document.getElementById(targetId) : null);
    el?.focus();
  }
</script>

<!-- Skip link: the first Tab stop on the page, hidden until focused. Moves focus programmatically
     rather than following the hash so no hash entry is added to browser history or SvelteKit
     navigation state. -->
<a
  href={`#${targetId}`}
  onclick={handleClick}
  class="bg-background text-primary ring-ring sr-only z-[90] rounded-full text-sm font-medium shadow-lg ring-2 focus:not-sr-only focus:fixed focus:top-3 focus:left-3 focus:px-4 focus:py-2"
>
  {label}
</a>
