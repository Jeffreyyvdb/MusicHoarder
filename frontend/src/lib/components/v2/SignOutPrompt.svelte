<script lang="ts">
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { signOutPrompt } from '#lib/stores/sign-out-prompt.svelte.ts';

  const songs = $derived(signOutPrompt.songs);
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
        {songs === 1 ? '1 song' : `${(songs ?? 0).toLocaleString()} songs`} downloaded to this iPhone
        will be removed. Your library keeps them.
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
