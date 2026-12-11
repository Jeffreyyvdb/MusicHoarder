<script lang="ts">
  import * as Command from '../index.ts';

  let {
    open = true,
    title = 'Command Palette',
    description = 'Search for a command to run...'
  }: {
    open?: boolean;
    title?: string;
    description?: string;
  } = $props();
</script>

<Command.Dialog {open} {title} {description} portalProps={{ disabled: true }}>
  <Command.Input placeholder="Search" />
  <Command.List aria-label="Search results">
    <Command.Item value="one">One</Command.Item>
  </Command.List>
</Command.Dialog>
