<script lang="ts">
  import { DropdownMenu as DropdownMenuPrimitive } from 'bits-ui';
  import { provideGlassMenu } from '#lib/glass/glass-menu.svelte.ts';

  let { open = $bindable(false), ...restProps }: DropdownMenuPrimitive.RootProps = $props();

  provideGlassMenu();
</script>

<DropdownMenuPrimitive.Root bind:open {...restProps} />
