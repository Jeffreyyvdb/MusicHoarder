<script lang="ts">
  import { cn } from '#lib/utils.ts';

  type Props = {
    playing?: boolean;
    class?: string;
  };

  const { playing = false, class: className }: Props = $props();
</script>

<span class={cn('mh-eq', playing && 'is-playing', className)} aria-hidden="true">
  <i></i><i></i><i></i>
</span>
