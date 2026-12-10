<script lang="ts">
  import { cn } from '#lib/utils.ts';

  type Props = {
    class?: string;
  };

  const { class: className }: Props = $props();
</script>

<!-- Minimal circular ring spinner rendered as a direct <svg> so transport button sizing and
     MH-1 hardware skin selectors (`button > svg`) apply identically to Play/Pause glyphs.
     Under prefers-reduced-motion, rotation stops and a static reduced-opacity ring remains. -->
<svg
  class={cn('animate-spin motion-reduce:animate-none motion-reduce:opacity-65', className)}
  viewBox="0 0 24 24"
  fill="none"
  aria-hidden="true"
>
  <circle class="opacity-20" cx="12" cy="12" r="9.5" stroke="currentColor" stroke-width="2.25" />
  <path
    class="opacity-90"
    d="M12 2.5a9.5 9.5 0 0 1 9.5 9.5h-2.25A7.25 7.25 0 0 0 12 4.75V2.5z"
    fill="currentColor"
  />
</svg>
