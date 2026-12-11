<script lang="ts">
  import { page } from '$app/state';
  import { isCatalogId } from '#lib/catalog-song.ts';
  import CatalogAlbumPage from '#lib/components/catalog/CatalogAlbumPage.svelte';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';

  const id = $derived(page.params.id ?? '');
  const valid = $derived(isCatalogId(id));

  $effect(() => {
    if (!valid) void replaceUrl('/library', { reset: true });
  });
</script>

{#if valid}
  {#key id}
    <CatalogAlbumPage {id} />
  {/key}
{/if}
