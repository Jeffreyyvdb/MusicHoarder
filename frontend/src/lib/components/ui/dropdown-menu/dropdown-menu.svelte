<script lang="ts">
  import { DropdownMenu as DropdownMenuPrimitive } from 'bits-ui';
  import { provideGlassMenu } from '#lib/glass/glass-menu.svelte.ts';
  import { glassLibrary } from '#lib/glass/glass.svelte.ts';
  import GlassMenuProvider from '#lib/glass/GlassMenuProvider.svelte';

  let { open = $bindable(false), ...restProps }: DropdownMenuPrimitive.RootProps = $props();

  const menu = provideGlassMenu();
  const library = $derived(glassLibrary());
</script>

{#if library}<GlassMenuProvider {library} {menu} />{/if}
<DropdownMenuPrimitive.Root bind:open {...restProps} />
