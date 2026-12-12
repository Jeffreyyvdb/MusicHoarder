<script lang="ts">
  import type { Snippet } from 'svelte';

  const { trigger }: { trigger: Snippet<[Record<string, unknown>]> } = $props();
</script>

{@render trigger({})}
