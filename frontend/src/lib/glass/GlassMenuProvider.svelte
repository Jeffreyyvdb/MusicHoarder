<!--
  Makes a menu's glass popup once the library is loaded (dropdown-menu.svelte renders this then). The
  library makes it in a component's init, and the menu's root may have been mounted before that.
  Renders nothing.
-->
<script lang="ts">
  import { glassActive } from './glass-mode.svelte.ts';
  import type { GlassMenu } from './glass-menu.svelte.ts';
  import type { glassLibrary } from './glass.svelte.ts';

  const {
    library,
    menu
  }: { library: NonNullable<ReturnType<typeof glassLibrary>>; menu: GlassMenu } = $props();

  // svelte-ignore state_referenced_locally
  menu.current = library.provideGlassMenu({ enabled: glassActive });
</script>
