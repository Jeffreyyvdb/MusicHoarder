<script lang="ts">
  import type { Snippet } from 'svelte';

  /**
   * A decorative circular determinate progress ring. Parent interactive controls provide the
   * accessible name (e.g. `aria-label` with counts), so this SVG stays `aria-hidden="true"`.
   * The unfilled track uses `--slider-track` (`text-slider-track`) to clear WCAG 2.2 SC 1.4.11
   * (>= 3:1) across light, dark, and Increase Contrast surfaces.
   */
  type Props = {
    radius: number;
    circumference: number;
    dashOffset: number;
    strokeWidth?: number;
    class?: string;
    children?: Snippet;
  };
  const {
    radius,
    circumference,
    dashOffset,
    strokeWidth = 4,
    class: className,
    children
  }: Props = $props();
</script>

<svg class={className} viewBox="0 0 44 44" aria-hidden="true">
  <g fill="none" stroke="currentColor" stroke-width={strokeWidth} stroke-linecap="round">
    <circle class="text-slider-track forced-colors:text-[CanvasText]" cx="22" cy="22" r={radius} />
    <circle
      class="text-primary transition-[stroke-dashoffset] duration-300 motion-reduce:transition-none forced-colors:text-[Highlight]"
      cx="22"
      cy="22"
      r={radius}
      transform="rotate(-90 22 22)"
      stroke-dasharray={circumference}
      stroke-dashoffset={dashOffset}
    />
    {@render children?.()}
  </g>
</svg>
