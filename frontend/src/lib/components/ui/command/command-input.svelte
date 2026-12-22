<script lang="ts">
  import { Command as CommandPrimitive } from 'bits-ui';
  import { cn } from '#lib/utils.js';
  import * as InputGroup from '#lib/components/ui/input-group/index.js';
  import SearchIcon from '@lucide/svelte/icons/search';

  let {
    ref = $bindable(null),
    class: className,
    value = $bindable(''),
    'aria-expanded': ariaExpanded,
    'aria-labelledby': ariaLabelledBy,
    ...restProps
  }: CommandPrimitive.InputProps = $props();

  // bits-ui@2.24.1 merges CommandInputState.props last, hardcoding aria-expanded="true"
  // and attaching aria-labelledby from Command.Root's hidden label. Re-apply explicit caller
  // overrides after `{...props}` while preserving bits-ui defaults when callers omit them.
  const ariaOverrides = $derived.by(() => {
    const overrides: Record<string, string | undefined> = {};
    if (ariaExpanded !== undefined) {
      overrides['aria-expanded'] = ariaExpanded === null ? undefined : String(ariaExpanded);
    }
    if (ariaLabelledBy !== undefined) {
      overrides['aria-labelledby'] = ariaLabelledBy ?? undefined;
    }
    return overrides;
  });
</script>

<div data-slot="command-input-wrapper" class="p-1 pb-0">
  <InputGroup.Root class="h-11! *:data-[slot=input-group-addon]:pl-2! md:h-8!">
    <CommandPrimitive.Input
      {value}
      data-slot="command-input"
      inputmode="search"
      enterkeyhint="search"
      autocapitalize="off"
      autocorrect="off"
      spellcheck={false}
      class={cn(
        'w-full text-base focus-visible:outline-hidden disabled:cursor-not-allowed disabled:opacity-50 md:text-sm',
        className
      )}
      {...restProps}
    >
      {#snippet child({ props })}
        <InputGroup.Input {...props} {...ariaOverrides} bind:value bind:ref />
      {/snippet}
    </CommandPrimitive.Input>
    <InputGroup.Addon>
      <SearchIcon class="text-muted-foreground size-4 shrink-0" />
    </InputGroup.Addon>
  </InputGroup.Root>
</div>
