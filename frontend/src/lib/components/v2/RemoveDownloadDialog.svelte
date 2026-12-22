<script lang="ts">
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { removeDownloadDescription } from '#lib/components/v2/remove-download-copy.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

  type Props = {
    open?: boolean;
    songId: number;
    songTitle: string;
    onconfirm: () => void | Promise<void>;
  };

  let { open = $bindable(false), songId, songTitle, onconfirm }: Props = $props();

  // Compute live while open (works in SSR and avoids subscribing idle rows to `downloadsStore.library`),
  // and keep the last description while closing so the dialog text does not flicker during fade-out.
  let lastDescription = $state('');
  const liveDescription = $derived(
    open
      ? removeDownloadDescription({
          songId,
          songTitle,
          state: downloadsStore.stateOf(songId),
          collections: downloadsStore.library.collections
        })
      : ''
  );

  $effect(() => {
    if (liveDescription) lastDescription = liveDescription;
  });

  const description = $derived(liveDescription || lastDescription);

  let confirming = false;
  $effect(() => {
    if (open) confirming = false;
  });

  function handleConfirm() {
    if (confirming) return;
    confirming = true;
    void onconfirm();
  }
</script>

<AlertDialog.Root bind:open>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Remove download?</AlertDialog.Title>
      <AlertDialog.Description>{description}</AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Keep</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={handleConfirm}>Remove</AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
