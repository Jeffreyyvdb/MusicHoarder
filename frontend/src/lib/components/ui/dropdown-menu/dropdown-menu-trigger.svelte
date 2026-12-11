<script lang="ts">
  import { DropdownMenu as DropdownMenuPrimitive } from 'bits-ui';
  import { glassMenuAnchor, useGlassMenu } from '#lib/glass/glass-menu.svelte.ts';

  let { ref = $bindable(null), ...restProps }: DropdownMenuPrimitive.TriggerProps = $props();

  const glass = useGlassMenu();
</script>

<DropdownMenuPrimitive.Trigger
  bind:ref
  data-slot="dropdown-menu-trigger"
  {...restProps}
  {@attach glassMenuAnchor(glass)}
/>
