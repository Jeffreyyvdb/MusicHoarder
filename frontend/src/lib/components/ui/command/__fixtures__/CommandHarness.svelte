<script lang="ts">
  import * as Command from '../index.ts';

  let {
    label = 'Search commands',
    listLabel = 'Search results',
    useCustomChild = false,
    ariaExpanded,
    ariaLabelledBy
  }: {
    label?: string;
    listLabel?: string;
    useCustomChild?: boolean;
    ariaExpanded?: boolean | 'true' | 'false' | null;
    ariaLabelledBy?: string | null;
  } = $props();
</script>

<Command.Root {label} shouldFilter={false}>
  <Command.Input
    placeholder="Search"
    aria-expanded={ariaExpanded}
    aria-labelledby={ariaLabelledBy}
  />
  {#if useCustomChild}
    <Command.List aria-label={listLabel}>
      {#snippet child({ props })}
        <div {...props} data-custom-list="">
          <Command.Viewport>
            <Command.Item value="one">One</Command.Item>
          </Command.Viewport>
        </div>
      {/snippet}
    </Command.List>
  {:else}
    <Command.List aria-label={listLabel}>
      <Command.Group heading="Results">
        <Command.Item value="one">One</Command.Item>
        <Command.Item value="two">Two</Command.Item>
      </Command.Group>
    </Command.List>
  {/if}
</Command.Root>
