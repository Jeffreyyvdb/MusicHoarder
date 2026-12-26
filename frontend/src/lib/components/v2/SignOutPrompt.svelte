<script lang="ts">
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { signOutPrompt } from '#lib/stores/sign-out-prompt.svelte.ts';

  const songs = $derived(signOutPrompt.songs);
  // The count stays while the dialog fades out.
  let lastSongs = $state(0);
  $effect.pre(() => {
    if (songs !== null) lastSongs = songs;
  });
  const count = $derived(songs ?? lastSongs);
</script>

<AlertDialog.Root
  open={songs !== null}
  onOpenChange={(open) => {
    if (!open) signOutPrompt.answer(false);
  }}
>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Sign out and remove downloads?</AlertDialog.Title>
      <AlertDialog.Description>
        {count === 1 ? '1 song' : `${count.toLocaleString()} songs`} downloaded to this phone will be
        removed. Your library keeps them.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={() => signOutPrompt.answer(true)}>
        Sign out
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
