<!-- The app's overlays over a long page of images, for perf/src/web/glass-overlays-probe.ts. `vite dev` only (+page.ts). -->
<script lang="ts">
  import { onMount } from 'svelte';
  import { toast } from 'svelte-sonner';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as Dialog from '#lib/components/ui/dialog/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { BottomSheet, BottomSheetAction } from '#lib/components/ui/bottom-sheet/index.ts';
  import * as Popover from '#lib/components/ui/popover/index.ts';
  import { Toaster } from '#lib/components/ui/sonner/index.ts';
  import { commandPalette } from '#lib/stores/command-palette.svelte.ts';

  let dialogOpen = $state(false);
  let longOpen = $state(false);
  let alertOpen = $state(false);
  let sheetOpen = $state(false);
  let name = $state('');
  let saved = $state('');
  let confirmed = $state('');
  let sheetDone = $state('');
  let undone = $state(0);

  // Pictures for the page behind the overlays: the glass pictures every one of them it covers.
  let images = $state<string[]>([]);
  onMount(() => {
    const canvas = document.createElement('canvas');
    canvas.width = 240;
    canvas.height = 240;
    const ctx = canvas.getContext('2d')!;
    images = Array.from({ length: 36 }, (_, i) => {
      const gradient = ctx.createLinearGradient(0, 0, 240, 240);
      gradient.addColorStop(0, `hsl(${i * 37} 85% 55%)`);
      gradient.addColorStop(1, `hsl(${i * 37 + 120} 75% 35%)`);
      ctx.fillStyle = gradient;
      ctx.fillRect(0, 0, 240, 240);
      ctx.fillStyle = 'rgb(255 255 255 / 0.85)';
      ctx.font = 'bold 64px sans-serif';
      ctx.fillText(String(i + 1), 24, 150);
      return canvas.toDataURL('image/png');
    });
  });
</script>

<div
  class="min-h-screen p-6 md:p-10"
  style="background: linear-gradient(135deg, #ff6b6b 0%, #feca57 25%, #48dbfb 50%, #1dd1a1 75%, #5f27cd 100%)"
>
  <p class="max-w-xl text-lg font-semibold text-black/80">
    Glass overlays probe. Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod
    tempor incididunt ut labore et dolore magna aliqua.
  </p>
  <div class="mt-6 flex flex-wrap items-center gap-3">
    <Button variant="gray" data-probe="open-dialog" onclick={() => (dialogOpen = true)}>
      Dialog
    </Button>
    <Button variant="gray" data-probe="open-long" onclick={() => (longOpen = true)}>
      Long dialog
    </Button>
    <Button variant="gray" data-probe="open-alert" onclick={() => (alertOpen = true)}>Alert</Button>
    <Button variant="gray" data-probe="open-sheet" onclick={() => (sheetOpen = true)}>Sheet</Button>
    <Button
      variant="gray"
      data-probe="toast"
      onclick={() =>
        toast.success('Added to library', {
          description: 'Track 7 is in your library now.',
          duration: 60_000,
          action: { label: 'Undo', onClick: () => undone++ }
        })
      }
    >
      Toast
    </Button>
    <Button variant="gray" data-probe="open-palette" onclick={() => commandPalette.setOpen(true)}>
      Palette
    </Button>
    <Popover.Root>
      <Popover.Trigger>
        {#snippet child({ props })}
          <Button {...props} variant="gray" data-probe="open-popover">Popover</Button>
        {/snippet}
      </Popover.Trigger>
      <Popover.Content data-probe="popover" align="start">
        <p>Popover text over the page's pictures.</p>
      </Popover.Content>
    </Popover.Root>
  </div>
  <p class="mt-4 text-black">
    saved: <span data-probe="saved">{saved}</span> · confirmed:
    <span data-probe="confirmed">{confirmed}</span> · sheet:
    <span data-probe="sheet-result">{sheetDone}</span> · undone:
    <span data-probe="undone">{undone}</span>
  </p>
  <div class="mt-8 grid grid-cols-3 gap-4 md:grid-cols-6">
    {#each images as src, i (i)}
      <img {src} alt="" class="aspect-square w-full rounded-xl object-cover" />
    {/each}
  </div>
  <div class="h-[60vh]"></div>
</div>

<Dialog.Root bind:open={dialogOpen}>
  <Dialog.Content data-probe="dialog">
    <Dialog.Header>
      <Dialog.Title>Rename playlist</Dialog.Title>
      <Dialog.Description>Everyone you shared it with sees the new name.</Dialog.Description>
    </Dialog.Header>
    <input
      data-probe="dialog-input"
      class="border-input h-9 rounded-md border bg-transparent px-3"
      bind:value={name}
      aria-label="Name"
    />
    <Dialog.Footer>
      <Dialog.Close>
        {#snippet child({ props })}
          <Button variant="outline" {...props}>Cancel</Button>
        {/snippet}
      </Dialog.Close>
      <Button
        data-probe="dialog-save"
        onclick={() => {
          saved = name;
          dialogOpen = false;
        }}
      >
        Save
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>

<Dialog.Root bind:open={longOpen}>
  <Dialog.Content data-probe="long">
    <Dialog.Header>
      <Dialog.Title>Release notes</Dialog.Title>
      <Dialog.Description>Everything that changed.</Dialog.Description>
    </Dialog.Header>
    {#each Array.from({ length: 30 }, (_, i) => i) as i (i)}
      <p data-probe="long-line">
        {i + 1}. Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor.
      </p>
    {/each}
  </Dialog.Content>
</Dialog.Root>

<AlertDialog.Root bind:open={alertOpen}>
  <AlertDialog.Content data-probe="alert">
    <AlertDialog.Header>
      <AlertDialog.Title>Delete this playlist?</AlertDialog.Title>
      <AlertDialog.Description>
        The tracks stay in your library. This cannot be undone.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel data-probe="alert-cancel">Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        data-probe="alert-action"
        variant="destructive"
        onclick={() => (confirmed = 'deleted')}
      >
        Delete
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<BottomSheet bind:open={sheetOpen} title="Queue" description="Up next" data-probe="sheet">
  {#snippet leading()}
    <BottomSheetAction onclick={() => (sheetOpen = false)}>Cancel</BottomSheetAction>
  {/snippet}
  {#snippet trailing()}
    <BottomSheetAction
      prominent
      data-probe="sheet-done"
      onclick={() => {
        sheetDone = 'done';
        sheetOpen = false;
      }}
    >
      Done
    </BottomSheetAction>
  {/snippet}
  <ul class="px-4">
    {#each Array.from({ length: 40 }, (_, i) => i) as i (i)}
      <li data-probe="sheet-row" class="border-border border-b py-3">Track {i + 1}</li>
    {/each}
  </ul>
</BottomSheet>

<!-- Loaded as the app layout loads it, so the palette stays its own chunk in the build. -->
{#await import('#lib/components/CommandPalette.svelte') then { default: CommandPalette }}
  <CommandPalette />
{/await}

<!-- The app layout and the share page each bring their own; this page has neither. -->
<Toaster position="top-center" />
