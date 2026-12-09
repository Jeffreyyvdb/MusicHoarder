<script lang="ts">
  import { page } from '$app/state';
  import LibraryV2 from '#lib/components/v2/LibraryV2.svelte';
  import YourLibraryV2 from '#lib/components/v2/YourLibraryV2.svelte';
  import { isLibraryRoot } from '#lib/nav.ts';

  // `/library` alone is Your Library; an album, an artist view and the source view share the path
  // and stay LibraryV2's.
  const root = $derived(isLibraryRoot(page.url));
</script>

{#if root}
  <YourLibraryV2 />
{:else}
  <LibraryV2 tab="albums" />
{/if}
