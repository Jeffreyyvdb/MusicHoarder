<script lang="ts">
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Loader2 } from '@lucide/svelte';

  type Props = {
    ref?: HTMLElement | null;
    label: string;
    onclick: () => void;
    disabled?: boolean;
    busy?: boolean;
    destructive?: boolean;
    ariaLabel?: string;
    /** The control's name in usage analytics, stamped by `scripts/usage/control-names.ts`. */
    'data-ui'?: string;
  };

  let {
    ref = $bindable(null),
    label,
    onclick,
    disabled = false,
    busy = false,
    destructive = false,
    ariaLabel,
    'data-ui': controlName
  }: Props = $props();
</script>

<!-- An action in a list: tint text (red for a destructive one), dimmed while unavailable. -->
<GroupedList.Row bind:ref data-ui={controlName} {onclick} {disabled} {busy} aria-label={ariaLabel}>
  <span
    class="text-body md:text-sm {disabled
      ? 'text-muted-foreground-dim'
      : destructive
        ? 'text-destructive-text'
        : 'text-primary'}"
  >
    {label}
  </span>
  {#snippet trailing()}
    {#if busy}
      <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
    {/if}
  {/snippet}
</GroupedList.Row>
