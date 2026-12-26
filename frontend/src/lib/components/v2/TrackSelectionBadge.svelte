<script lang="ts">
  import { Check } from '@lucide/svelte';
  import { cn } from '#lib/utils.ts';

  // Non-interactive compact row selection indicator rendered inside `<button data-row-main="">`.
  type Props = {
    checked: boolean;
  };
  const { checked }: Props = $props();
</script>

<span
  aria-hidden="true"
  class={cn(
    'grid size-5 shrink-0 place-items-center rounded-full border transition-colors',
    checked
      ? 'border-primary bg-primary text-primary-foreground'
      : 'border-muted-foreground/50 bg-transparent'
  )}
>
  {#if checked}
    <Check class="size-3 stroke-[3]" />
  {/if}
</span>
