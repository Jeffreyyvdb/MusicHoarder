<!-- The app's dropdown menus over colour, for perf/src/web/glass-menu-probe.ts. `vite dev` only (+page.ts). -->
<script lang="ts">
  import { Ellipsis, Music } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { RowActionMenuShell, type RowAction } from '#lib/components/ui/row-action-menu/index.ts';

  let chosen = $state('');
  let showHidden = $state(false);
  let sort = $state('name');
  let subChosen = $state('');
  let detachedOpen = $state(false);
  let detachedAt = $state({ x: 0, y: 0 });
  const detachedAnchor = $derived.by(() => {
    const { x, y } = detachedAt;
    return { getBoundingClientRect: () => new DOMRect(x, y, 0, 0) };
  });

  const rowActions: RowAction[][] = [0, 1, 2].map((g) =>
    Array.from({ length: 8 }, (_, i) => ({
      label: `Action ${g * 8 + i + 1}`,
      icon: Music,
      run: () => (chosen = `Action ${g * 8 + i + 1}`)
    }))
  );
</script>

<div
  class="min-h-screen p-10"
  style="background: linear-gradient(135deg, #ff6b6b 0%, #feca57 25%, #48dbfb 50%, #1dd1a1 75%, #5f27cd 100%)"
>
  <p class="max-w-xl text-lg font-semibold text-black/80">
    Glass menu probe. Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor
    incididunt ut labore et dolore magna aliqua.
  </p>
  <div class="mt-8 flex items-center gap-6">
    <DropdownMenu.Root>
      <DropdownMenu.Trigger>
        {#snippet child({ props })}
          <Button {...props} variant="gray" size="pill" data-probe="trigger-a">Options</Button>
        {/snippet}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content data-probe="content-a" class="w-56">
        <DropdownMenu.Label>Actions</DropdownMenu.Label>
        <DropdownMenu.Item onSelect={() => (chosen = 'Rename')}>Rename</DropdownMenu.Item>
        <DropdownMenu.Item onSelect={() => (chosen = 'Duplicate')}>Duplicate</DropdownMenu.Item>
        <DropdownMenu.Item onSelect={() => (chosen = 'Archive')}>Archive</DropdownMenu.Item>
        <DropdownMenu.Separator />
        <DropdownMenu.CheckboxItem bind:checked={showHidden}>Show hidden</DropdownMenu.CheckboxItem>
        <DropdownMenu.Separator />
        <DropdownMenu.RadioGroup bind:value={sort}>
          <DropdownMenu.RadioItem value="name">Sort by name</DropdownMenu.RadioItem>
          <DropdownMenu.RadioItem value="date">Sort by date</DropdownMenu.RadioItem>
        </DropdownMenu.RadioGroup>
        <DropdownMenu.Separator />
        <DropdownMenu.Sub>
          <DropdownMenu.SubTrigger data-probe="sub-trigger">Move to</DropdownMenu.SubTrigger>
          <DropdownMenu.SubContent data-probe="sub-content">
            <DropdownMenu.Item onSelect={() => (subChosen = 'Inbox')}>Inbox</DropdownMenu.Item>
            <DropdownMenu.Item onSelect={() => (subChosen = 'Library')}>Library</DropdownMenu.Item>
          </DropdownMenu.SubContent>
        </DropdownMenu.Sub>
        <DropdownMenu.Item variant="destructive" onSelect={() => (chosen = 'Delete')}>
          Delete
        </DropdownMenu.Item>
      </DropdownMenu.Content>
    </DropdownMenu.Root>

    {#each ['outline', 'gray'] as const as variant (variant)}
      <DropdownMenu.Root>
        <DropdownMenu.Trigger>
          {#snippet child({ props })}
            <Button {...props} {variant} data-probe="trigger-{variant}">{variant} trigger</Button>
          {/snippet}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content data-probe="content-{variant}">
          <DropdownMenu.Item>One</DropdownMenu.Item>
          <DropdownMenu.Item>Two</DropdownMenu.Item>
        </DropdownMenu.Content>
      </DropdownMenu.Root>
    {/each}

    <DropdownMenu.Root>
      <DropdownMenu.Trigger>
        {#snippet child({ props })}
          <Button
            {...props}
            variant="ghost"
            size="icon"
            aria-label="More"
            data-probe="trigger-icon"
          >
            <Ellipsis />
          </Button>
        {/snippet}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content data-probe="content-icon" align="end">
        <DropdownMenu.Item>One</DropdownMenu.Item>
        <DropdownMenu.Item>Two</DropdownMenu.Item>
      </DropdownMenu.Content>
    </DropdownMenu.Root>

    <RowActionMenuShell
      groups={rowActions}
      triggerLabel="Row actions"
      triggerProps={{ 'data-probe': 'trigger-row' }}
      sheetTitle="Row actions"
    />

    <!-- YourLibraryV2's shape: one menu for every row, opened at a point from a hidden trigger. -->
    <button
      type="button"
      data-probe="open-detached"
      class="rounded-full bg-black/70 px-4 py-2 text-white"
      onclick={(e) => {
        const r = e.currentTarget.getBoundingClientRect();
        detachedAt = { x: r.left, y: r.bottom };
        detachedOpen = true;
      }}
    >
      Detached
    </button>
    <DropdownMenu.Root bind:open={detachedOpen}>
      <DropdownMenu.Trigger>
        {#snippet child({ props })}
          <span {...props} tabindex="-1" aria-hidden="true" class="sr-only"></span>
        {/snippet}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content data-probe="content-detached" customAnchor={detachedAnchor} detached>
        <DropdownMenu.Item onSelect={() => (chosen = 'Detached one')}>One</DropdownMenu.Item>
        <DropdownMenu.Item>Two</DropdownMenu.Item>
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  </div>
  <p class="mt-6 text-black">
    chosen: <span data-probe="chosen">{chosen}</span> · hidden:
    <span data-probe="hidden">{showHidden}</span> · sort: <span data-probe="sort">{sort}</span> ·
    sub: <span data-probe="sub">{subChosen}</span>
  </p>
  <div class="mt-10 grid max-w-2xl grid-cols-3 gap-4">
    {#each Array.from({ length: 9 }, (_, i) => i) as i (i)}
      <div class="h-24 rounded-xl" style="background: hsl({i * 40} 80% 55%)"></div>
    {/each}
  </div>
</div>
