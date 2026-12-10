<script lang="ts">
  import { Film } from '@lucide/svelte';
  import type { Snippet } from 'svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';
  import { videoBackdropPrefs } from '#lib/stores/video-backdrop-prefs.svelte.ts';

  type Props = {
    playable: boolean;
    before?: Snippet;
    after?: Snippet;
  };
  const { playable, before, after }: Props = $props();
</script>

<DropdownMenu.Sub>
  <DropdownMenu.SubTrigger>
    <Film />
    Music video
  </DropdownMenu.SubTrigger>
  <DropdownMenu.SubContent class="min-w-56">
    {#if before}
      {@render before()}
    {/if}
    {#if playable}
      <DropdownMenu.CheckboxItem
        checked={videoBackdropPrefs.enabled}
        onCheckedChange={(v) => videoBackdropPrefs.setEnabled(v)}
      >
        Show as background
      </DropdownMenu.CheckboxItem>
      <DropdownMenu.CheckboxItem
        checked={shortcutPrefs.enabled}
        onCheckedChange={(v) => shortcutPrefs.setEnabled(v)}
      >
        Single-key shortcuts
      </DropdownMenu.CheckboxItem>
    {/if}
    {#if after}
      {@render after()}
    {/if}
  </DropdownMenu.SubContent>
</DropdownMenu.Sub>
