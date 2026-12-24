<script lang="ts">
  import { toast } from 'svelte-sonner';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { removeSongFromLibrary } from '#lib/api-client.ts';
  import { afterSongRemoved } from '#lib/library/after-song-removed.ts';

  type Props = { open?: boolean; songId: number; label: string };
  let { open = $bindable(false), songId, label }: Props = $props();

  async function remove() {
    try {
      await removeSongFromLibrary(songId);
      toast.success(`Removed ${label}`);
      afterSongRemoved(songId);
    } catch (err) {
      toast.error('Couldn’t remove the song', {
        description: err instanceof Error ? err.message : undefined
      });
    }
  }
</script>

<AlertDialog.Root bind:open>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Remove from your library?</AlertDialog.Title>
      <AlertDialog.Description>
        “{label}” leaves your library and your playlists. This can’t be undone.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Keep</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={() => void remove()}>
        Remove
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
